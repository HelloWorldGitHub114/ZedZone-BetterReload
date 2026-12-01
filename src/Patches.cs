using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BepInEx.Unity.IL2CPP.Hook;
using HarmonyLib;
using Il2CppInterop.Common;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.Runtime;
using UnityEngine;
using UnityEngine.UI;

namespace ZedZone.BetterReload
{
    /// <summary>
    /// 使用原生钩子拦截 GameInputManager 按钮查询：未触发一键压弹快捷键时零分配直接转发原函数；
    /// 若检测到其他模组已对任一目标打过 Harmony/原生补丁或原生挂钩失败，则整组原子回退到 HarmonyX 补丁以保证共存。
    /// </summary>
    internal static unsafe class NativeInputHooks
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate byte GetButtonNativeDelegate(IntPtr buttonName, IntPtr methodInfo);

        private static volatile bool _unloading;

        private static INativeDetour _detourGetButton;
        private static INativeDetour _detourGetButtonDown;
        private static INativeDetour _detourGetButtonUp;

        private static GetButtonNativeDelegate _cbGetButton;
        private static GetButtonNativeDelegate _cbGetButtonDown;
        private static GetButtonNativeDelegate _cbGetButtonUp;

        private static GetButtonNativeDelegate _origGetButton;
        private static GetButtonNativeDelegate _origGetButtonDown;
        private static GetButtonNativeDelegate _origGetButtonUp;

        internal static bool IsNativeActive { get; private set; }
        internal static bool IsReady { get; private set; }

        internal static int Install(Harmony harmony)
        {
            _unloading = false;
            IsNativeActive = false;
            IsReady = false;

            RuntimeHelpers.RunClassConstructor(typeof(GameInputManager).TypeHandle);

            IntPtr ptrGet = IntPtr.Zero, ptrDown = IntPtr.Zero, ptrUp = IntPtr.Zero;
            bool canUseNative =
                TryResolveCleanNativeTarget(nameof(GameInputManager.GetButton), out ptrGet) &&
                TryResolveCleanNativeTarget(nameof(GameInputManager.GetButtonDown), out ptrDown) &&
                TryResolveCleanNativeTarget(nameof(GameInputManager.GetButtonUp), out ptrUp);

            if (canUseNative)
            {
                _cbGetButton = GetButtonDetour;
                _cbGetButtonDown = GetButtonDownDetour;
                _cbGetButtonUp = GetButtonUpDetour;

                if (TryApplyDetour(nameof(GameInputManager.GetButton), ptrGet, _cbGetButton, out _detourGetButton, out _origGetButton) &&
                    TryApplyDetour(nameof(GameInputManager.GetButtonDown), ptrDown, _cbGetButtonDown, out _detourGetButtonDown, out _origGetButtonDown) &&
                    TryApplyDetour(nameof(GameInputManager.GetButtonUp), ptrUp, _cbGetButtonUp, out _detourGetButtonUp, out _origGetButtonUp))
                {
                    IsNativeActive = true;
                    IsReady = true;
                    return 3;
                }

                // 任意一个原生入口失败则原子回滚全部原生钩子，避免半挂钩导致原版按键漏触发。
                Uninstall();
            }

            if (harmony != null && InstallHarmonyFallback(harmony))
            {
                IsReady = true;
                Plugin.Logs?.LogInfo("GameInputManager input isolation switched to Harmony fallback for mod coexistence.");
            }
            else
            {
                Plugin.Logs?.LogWarning("GameInputManager input isolation failed to install both native and Harmony hooks.");
            }

            return 0;
        }

        private static bool InstallHarmonyFallback(Harmony harmony)
        {
            Type[] fallbackTypes =
            {
                typeof(Patch_GameInputManager_GetButton_Fallback),
                typeof(Patch_GameInputManager_GetButtonDown_Fallback),
                typeof(Patch_GameInputManager_GetButtonUp_Fallback),
            };

            try
            {
                for (int i = 0; i < fallbackTypes.Length; i++)
                    harmony.PatchAll(fallbackTypes[i]);
                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logs?.LogWarning($"Harmony fallback for GameInputManager failed: {ex.Message}");
                return false;
            }
        }

        internal static void Uninstall()
        {
            _unloading = true;
            IsNativeActive = false;
            IsReady = false;

            TryDisposeDetour(ref _detourGetButton, ref _cbGetButton, ref _origGetButton, nameof(GameInputManager.GetButton));
            TryDisposeDetour(ref _detourGetButtonDown, ref _cbGetButtonDown, ref _origGetButtonDown, nameof(GameInputManager.GetButtonDown));
            TryDisposeDetour(ref _detourGetButtonUp, ref _cbGetButtonUp, ref _origGetButtonUp, nameof(GameInputManager.GetButtonUp));
        }

        private static void TryDisposeDetour(
            ref INativeDetour detour,
            ref GetButtonNativeDelegate callback,
            ref GetButtonNativeDelegate original,
            string name)
        {
            if (detour == null) return;
            try
            {
                detour.Dispose();
                detour = null;
                callback = null;
                original = null;
            }
            catch (Exception ex)
            {
                // 解除失败时保留 detour、回调与原函数委托，保证后续原生跳入可安全透传而不发生空引用或悬垂回调。
                Plugin.Logs?.LogWarning($"Failed to dispose native input hook {name}; keeping pass-through alive: {ex.Message}");
            }
        }

        private static bool TryResolveCleanNativeTarget(string methodName, out IntPtr nativePtr)
        {
            nativePtr = IntPtr.Zero;
            try
            {
                var method = AccessTools.Method(typeof(GameInputManager), methodName, new[] { typeof(string) });
                if (method == null) return false;

                if (Harmony.GetPatchInfo(method) != null)
                {
                    Plugin.Logs?.LogInfo($"Detected existing Harmony patch on GameInputManager.{methodName}; using Harmony chain.");
                    return false;
                }

                var field = Il2CppInteropUtils.GetIl2CppMethodInfoPointerFieldForGeneratedMethod(method);
                if (field == null) return false;

                IntPtr methodInfoPtr = (IntPtr)field.GetValue(null);
                if (methodInfoPtr == IntPtr.Zero) return false;

                nativePtr = UnityVersionHandler.Wrap((Il2CppMethodInfo*)methodInfoPtr).MethodPointer;
                if (nativePtr == IntPtr.Zero) return false;

                if (HasNativeJumpPrologue(nativePtr))
                {
                    Plugin.Logs?.LogInfo($"Detected existing native detour on GameInputManager.{methodName}; using Harmony chain.");
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                Plugin.Logs?.LogWarning($"Native input target check {methodName} failed: {ex.Message}");
                return false;
            }
        }

        private static bool HasNativeJumpPrologue(IntPtr nativePtr)
        {
            byte b0 = *(byte*)nativePtr;
            byte b1 = *((byte*)nativePtr + 1);
            if (b0 == 0xE9 || b0 == 0xEB) return true;
            if (b0 == 0xFF && b1 == 0x25) return true;
            if ((b0 == 0x48 || b0 == 0x49) && b1 >= 0xB8 && b1 <= 0xBF) return true;
            return false;
        }

        private static bool TryApplyDetour(
            string methodName,
            IntPtr nativePtr,
            GetButtonNativeDelegate callback,
            out INativeDetour detour,
            out GetButtonNativeDelegate original)
        {
            detour = null;
            original = null;
            try
            {
                detour = INativeDetour.CreateAndApply(nativePtr, callback, out original);
                return detour != null && original != null;
            }
            catch (Exception ex)
            {
                Plugin.Logs?.LogWarning($"Native input hook {methodName} failed: {ex.Message}");
                return false;
            }
        }

        private static byte GetButtonDetour(IntPtr buttonName, IntPtr methodInfo)
        {
            if (_unloading || !ReloadCoordinator.IsSuppressingVanillaKey)
                return _origGetButton(buttonName, methodInfo);
            return InvokeWithSuppression(buttonName, methodInfo, _origGetButton);
        }

        private static byte GetButtonDownDetour(IntPtr buttonName, IntPtr methodInfo)
        {
            if (_unloading || !ReloadCoordinator.IsSuppressingVanillaKey)
                return _origGetButtonDown(buttonName, methodInfo);
            return InvokeWithSuppression(buttonName, methodInfo, _origGetButtonDown);
        }

        private static byte GetButtonUpDetour(IntPtr buttonName, IntPtr methodInfo)
        {
            if (_unloading || !ReloadCoordinator.IsSuppressingVanillaKey)
                return _origGetButtonUp(buttonName, methodInfo);
            return InvokeWithSuppression(buttonName, methodInfo, _origGetButtonUp);
        }

        private static byte InvokeWithSuppression(IntPtr buttonName, IntPtr methodInfo, GetButtonNativeDelegate orig)
        {
            try
            {
                if (buttonName != IntPtr.Zero)
                {
                    string managedName = IL2CPP.Il2CppStringToManaged(buttonName);
                    if (ReloadCoordinator.ShouldSuppressButton(managedName))
                        return 0;
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("native-input-suppress", ex);
            }

            return orig(buttonName, methodInfo);
        }
    }

    [HarmonyPatch(typeof(GameInputManager), nameof(GameInputManager.GetButton), new[] { typeof(string) })]
    internal static class Patch_GameInputManager_GetButton_Fallback
    {
        [HarmonyPrefix]
        private static bool Prefix(string buttonName, ref bool __result)
        {
            if (!ReloadCoordinator.IsSuppressingVanillaKey) return true;
            if (ReloadCoordinator.ShouldSuppressButton(buttonName))
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameInputManager), nameof(GameInputManager.GetButtonDown), new[] { typeof(string) })]
    internal static class Patch_GameInputManager_GetButtonDown_Fallback
    {
        [HarmonyPrefix]
        private static bool Prefix(string buttonName, ref bool __result)
        {
            if (!ReloadCoordinator.IsSuppressingVanillaKey) return true;
            if (ReloadCoordinator.ShouldSuppressButton(buttonName))
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(GameInputManager), nameof(GameInputManager.GetButtonUp), new[] { typeof(string) })]
    internal static class Patch_GameInputManager_GetButtonUp_Fallback
    {
        [HarmonyPrefix]
        private static bool Prefix(string buttonName, ref bool __result)
        {
            if (!ReloadCoordinator.IsSuppressingVanillaKey) return true;
            if (ReloadCoordinator.ShouldSuppressButton(buttonName))
            {
                __result = false;
                return false;
            }
            return true;
        }
    }

    [HarmonyPatch(typeof(CharacterInput), nameof(CharacterInput.Update))]
    internal static class Patch_CharacterInput_Update
    {
        [HarmonyPrefix]
        private static void Prefix(CharacterInput __instance)
        {
            try
            {
                ReloadCoordinator.OnCharacterInputUpdatePrefix(__instance);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("input-update", ex);
            }
        }
    }

    [HarmonyPatch(typeof(CharacterActionManager), nameof(CharacterActionManager.OnLoadMagazineFinished), new[] { typeof(CharacterActionData) })]
    internal static class Patch_CharacterActionManager_OnLoadMagazineFinished
    {
        [HarmonyPostfix]
        private static void Postfix(CharacterActionData m_characterActionData)
        {
            try
            {
                ReloadCoordinator.OnLoadMagazineFinishedPostfix(m_characterActionData);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("load-finished", ex);
            }
        }
    }

    [HarmonyPatch(typeof(CharacterActionManager), nameof(CharacterActionManager.CancelPlayerAction))]
    internal static class Patch_CharacterActionManager_CancelPlayerAction
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            try
            {
                ReloadCoordinator.OnCancelPlayerActionPrefix();
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("cancel-player", ex);
            }
        }
    }

    [HarmonyPatch(typeof(CharacterActionManager), nameof(CharacterActionManager.OnActionCancel), new[] { typeof(CharacterActionData) })]
    internal static class Patch_CharacterActionManager_OnActionCancel
    {
        [HarmonyPostfix]
        private static void Postfix(CharacterActionData m_characterActionData)
        {
            try
            {
                ReloadCoordinator.OnActionCanceled(m_characterActionData);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("action-cancel", ex);
            }
        }
    }

    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.GetAllItemListById), new[] { typeof(CharacterData), typeof(int) })]
    internal static class Patch_BasicCharacterController_GetAllItemListById_NestedAmmo
    {
        [HarmonyPostfix]
        private static void Postfix(
            CharacterData m_characterData,
            int m_itemID,
            ref Il2CppSystem.Collections.Generic.List<ItemData> __result)
        {
            if (!Plugin.EnableNestedAmmoFallback.Value) return;
            try
            {
                if (__result == null || !NestedAmmoHelper.IsLocalPlayerCharacterData(m_characterData)) return;
                int added = NestedAmmoHelper.AppendNestedAmmoItems(m_characterData, m_itemID, __result);
                if (added > 0 && Plugin.VerboseLog.Value)
                    Plugin.LogVerbose($"Nested ammo fallback added {added} stack(s) for itemId={m_itemID}.");
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("nested-ammo-list", ex);
            }
        }
    }

    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.RemoveItemFromCharacter), new[] { typeof(CharacterData), typeof(ItemData), typeof(bool) })]
    internal static class Patch_BasicCharacterController_RemoveItemFromCharacter_NestedAmmo
    {
        [HarmonyPostfix]
        private static void Postfix(
            CharacterData characterData,
            ItemData m_itemData,
            bool m_executeOnChange,
            ref bool __result)
        {
            if (__result || !Plugin.EnableNestedAmmoFallback.Value) return;
            try
            {
                if (!NestedAmmoHelper.IsLocalPlayerCharacterData(characterData)) return;
                if (NestedAmmoHelper.TryRemoveNestedItem(characterData, m_itemData, m_executeOnChange))
                {
                    __result = true;
                    if (Plugin.VerboseLog.Value)
                        Plugin.LogVerbose($"Nested ammo fallback removed itemId={m_itemData?.itemId}.");
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("nested-ammo-remove", ex);
            }
        }
    }

    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.FindOwnerInventoryData), new[] { typeof(CharacterData), typeof(ItemData) })]
    internal static class Patch_BasicCharacterController_FindOwnerInventoryData_Nested
    {
        [HarmonyPostfix]
        private static void Postfix(CharacterData characterData, ItemData m_itemData, ref InventoryData __result)
        {
            if (__result != null || !Plugin.ReturnToNestedOriginalSlot.Value) return;
            try
            {
                if (!NestedAmmoHelper.IsLocalPlayerCharacterData(characterData)) return;
                var found = NestedAmmoHelper.FindOwnerInventoryRecursive(characterData, m_itemData);
                if (found != null)
                {
                    __result = found;
                    if (Plugin.VerboseLog.Value)
                        Plugin.LogVerbose($"Resolved nested owner inventory for itemId={m_itemData?.itemId}.");
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("find-owner-inv", ex);
            }
        }
    }

    [HarmonyPatch(typeof(BasicCharacterController), nameof(BasicCharacterController.IsCharacterOwnedInventory), new[] { typeof(CharacterData), typeof(InventoryData) })]
    internal static class Patch_BasicCharacterController_IsCharacterOwnedInventory_Nested
    {
        [HarmonyPostfix]
        private static void Postfix(CharacterData m_characterData, InventoryData m_inventoryData, ref bool __result)
        {
            if (__result || !Plugin.ReturnToNestedOriginalSlot.Value) return;
            try
            {
                if (!NestedAmmoHelper.IsLocalPlayerCharacterData(m_characterData)) return;
                if (NestedAmmoHelper.IsCarriedInventory(m_characterData, m_inventoryData))
                {
                    __result = true;
                    if (Plugin.VerboseLog.Value)
                        Plugin.LogVerbose("Recognized nested carried inventory as character-owned for vacated-slot return.");
                }
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("is-owned-inv", ex);
            }
        }
    }

    [HarmonyPatch(typeof(HumanCharacterController), nameof(HumanCharacterController.OnMouseDown_Leven), new[] { typeof(int) })]
    internal static class Patch_HumanCharacterController_OnMouseDown_AutoReload
    {
        [HarmonyPrefix]
        private static void Prefix(HumanCharacterController __instance, int mouseIndex, out bool __state)
        {
            __state = false;
            try
            {
                __state = ReloadCoordinator.ShouldTriggerEmptyClickOnMouseDownPrefix(__instance, mouseIndex);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("mouse-down-prefix", ex);
            }
        }

        [HarmonyPostfix]
        private static void Postfix(HumanCharacterController __instance, int mouseIndex, bool __state)
        {
            try
            {
                ReloadCoordinator.OnPlayerMouseDownPostfix(__instance, mouseIndex, __state);
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("mouse-down-postfix", ex);
            }
        }
    }

    [HarmonyPatch(typeof(RangedWeaponInfoPanel), nameof(RangedWeaponInfoPanel.SyncBulletIconsAfterFire))]
    internal static class Patch_RangedWeaponInfoPanel_SyncBulletIconsAfterFire
    {
        [ThreadStatic]
        private static (int Depth, IntPtr Panel) _scope;

        internal static bool IsSyncing(RangedWeaponInfoPanel panel)
        {
            return _scope.Depth > 0 && _scope.Panel == NestedAmmoHelper.Key(panel);
        }

        [HarmonyPrefix]
        private static void Prefix(RangedWeaponInfoPanel __instance, out (int, IntPtr) __state)
        {
            __state = _scope;
            _scope = (_scope.Depth + 1, NestedAmmoHelper.Key(__instance));
        }

        [HarmonyPostfix]
        private static void Postfix((int, IntPtr) __state)
        {
            _scope = __state;
        }

        // 原方法或其他补丁抛异常时也退出开火范围，避免后续正常刷新误走缓存。
        [HarmonyFinalizer]
        private static void Finalizer((int, IntPtr) __state)
        {
            _scope = __state;
        }
    }

    [HarmonyPatch(typeof(RangedWeaponInfoPanel), nameof(RangedWeaponInfoPanel.Refresh))]
    internal static class Patch_RangedWeaponInfoPanel_Refresh
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            Patch_RangedWeaponInfoPanel_RefreshInventoryBullet.Invalidate();
        }
    }

    [HarmonyPatch(typeof(RangedWeaponInfoPanel), nameof(RangedWeaponInfoPanel.OnReloadFinished))]
    internal static class Patch_RangedWeaponInfoPanel_OnReloadFinished
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            Patch_RangedWeaponInfoPanel_RefreshInventoryBullet.Invalidate();
        }
    }

    [HarmonyPatch(typeof(GameController), nameof(GameController.ReloadItemRegistry))]
    internal static class Patch_GameController_ReloadItemRegistry
    {
        [HarmonyPrefix]
        private static void Prefix()
        {
            ClearCaches();
        }

        [HarmonyFinalizer]
        private static void Finalizer()
        {
            ClearCaches();
        }

        private static void ClearCaches()
        {
            // 热重载会重建物品定义，也可能继续使用同一个 ItemManager。
            NestedAmmoHelper.ClearMetadataCache();
            Patch_RangedWeaponInfoPanel_RefreshInventoryBullet.Invalidate();
        }
    }

    [HarmonyPatch(typeof(RangedWeaponInfoPanel), nameof(RangedWeaponInfoPanel.RefreshInventoryBullet))]
    internal static class Patch_RangedWeaponInfoPanel_RefreshInventoryBullet
    {
        private const float MaxReserveAge = 1f;

        // 指针只用于比较当前对象身份，缓存不持有 IL2CPP 对象。
        private readonly record struct ReserveKey(
            IntPtr Panel, IntPtr Text, IntPtr Character, IntPtr CharacterData, IntPtr Weapon,
            IntPtr WeaponData, IntPtr WeaponAttr, IntPtr ItemManager, bool IncludeMagAmmo,
            bool NestedAmmoFallback, HudReserveAmmoStyle Style);

        private readonly record struct MagCacheKey(IntPtr CharacterData, IntPtr WeaponAttr, IntPtr ItemManager);

        private static ReserveKey _reserveKey;
        private static float _reserveTime;
        private static string _reserveText;
        private static string _renderedText;
        private static int _overflowTextId;
        private static Text _overflowText;
        private static HorizontalWrapMode _originalOverflow;

        // 仅做同帧去重：开火期高频调用已由 Prefix 零扫描短路，非开火期随原版 0.25s 轮询实时重算，杜绝拾取/卸弹匣后的显示滞后。
        private static int _magCacheFrame = -1;
        private static MagCacheKey _magCacheKey;
        private static int _magCacheLooseAmmo;
        private static int _magCacheAmmo;

        internal static void Invalidate()
        {
            _reserveKey = default;
            _reserveText = null;
            _renderedText = null;
            _magCacheFrame = -1;
        }

        internal static void RestoreOverflowOnUnload()
        {
            try
            {
                if (_overflowText != null)
                    RestoreOverflow(_overflowText);
                else if (_overflowTextId != 0 && RangedWeaponInfoPanel._instance != null)
                    RestoreOverflow(RangedWeaponInfoPanel._instance.gunAmmoText);
            }
            catch { }
            finally
            {
                _overflowText = null;
                _overflowTextId = 0;
            }
        }

        [HarmonyPrefix]
        [HarmonyPriority(Priority.Last)]
        private static bool Prefix(RangedWeaponInfoPanel __instance, bool __runOriginal)
        {
            if (!__runOriginal || _reserveText == null ||
                !Patch_RangedWeaponInfoPanel_SyncBulletIconsAfterFire.IsSyncing(__instance))
                return true;

            try
            {
                float age = Time.unscaledTime - _reserveTime;
                if (age < 0f || age > MaxReserveAge ||
                    !TryGetState(__instance, out var state) || state.Key != _reserveKey)
                    return true;

                string current = state.Text.text;
                // 其他模组可能接管了这段文本，交给正常刷新链路处理。
                if (current != _renderedText)
                {
                    Invalidate();
                    return true;
                }

                // 开火只改枪内弹量，背包备弹由库存事件和原版轮询独立刷新。
                string desired = __instance.ShowLoadedAmmoInText()
                    ? $"{BasicRangedWeapon.GetLoadedAmmo(state.WeaponData)}/{_reserveText}"
                    : _reserveText;
                if (current != desired)
                    state.Text.text = desired;
                _renderedText = desired;
                return false;
            }
            catch (Exception ex)
            {
                Invalidate();
                Plugin.LogOnce("hud-fire-ammo", ex);
                return true;
            }
        }

        [HarmonyPostfix]
        [HarmonyPriority(Priority.First)]
        private static void Postfix(RangedWeaponInfoPanel __instance, bool __runOriginal)
        {
            // HarmonyX 跳过原方法时仍会执行后缀，此时文本已经是最终值。
            if (!__runOriginal) return;
            _reserveKey = default;
            _reserveText = null;
            _renderedText = null;

            try
            {
                if (!TryGetState(__instance, out var state))
                {
                    if (__instance != null)
                        RestoreOverflow(__instance.gunAmmoText);
                    return;
                }

                // 先读取原版刚写入的散弹数，省去重复的库存查询，并给其他 HUD 后缀留出覆盖机会。
                var text = state.Text;
                string vanilla = text.text;
                if (!TryParseLooseAmmo(vanilla, out int separator, out int looseAmmo))
                {
                    RestoreOverflow(text);
                    return;
                }

                float now = Time.unscaledTime;
                int magAmmo = 0;
                if (state.Key.IncludeMagAmmo && state.Attr.feedingType == ItemAttr_RangedWeapon.FeedingType.Magazine)
                {
                    int frame = Time.frameCount;
                    var magKey = new MagCacheKey(state.Key.CharacterData, state.Key.WeaponAttr, state.Key.ItemManager);
                    if (_magCacheFrame == frame &&
                        magKey == _magCacheKey &&
                        looseAmmo == _magCacheLooseAmmo)
                    {
                        magAmmo = _magCacheAmmo;
                    }
                    else
                    {
                        magAmmo = NestedAmmoHelper.CountCompatibleMagazineAmmo(state.Character, state.Attr);
                        _magCacheFrame = frame;
                        _magCacheKey = magKey;
                        _magCacheLooseAmmo = looseAmmo;
                        _magCacheAmmo = magAmmo;
                    }
                }

                bool split = magAmmo > 0 && state.Key.Style == HudReserveAmmoStyle.Split;
                UpdateOverflow(text, split);

                string reserve;
                string desired = vanilla;
                if (magAmmo > 0)
                {
                    reserve = split ? $"{looseAmmo}+{magAmmo}" : ((long)looseAmmo + magAmmo).ToString();
                    desired = separator < 0 ? reserve : string.Concat(vanilla.AsSpan(0, separator + 1), reserve.AsSpan());
                    if (vanilla != desired)
                        text.text = desired;
                }
                else
                {
                    reserve = separator < 0 ? vanilla : vanilla.Substring(separator + 1);
                }

                _reserveKey = state.Key;
                _reserveTime = now;
                _reserveText = reserve;
                _renderedText = desired;
            }
            catch (Exception ex)
            {
                Plugin.LogOnce("hud-mag-ammo", ex);
            }
        }

        private static bool TryGetState(
            RangedWeaponInfoPanel panel,
            out (Text Text, BasicCharacterController Character, ItemData WeaponData, ItemAttr_RangedWeapon Attr, ReserveKey Key) state)
        {
            state = default;
            if (panel == null) return false;
            var text = panel.gunAmmoText;
            var weapon = panel.weapon;
            if (text == null || weapon == null) return false;

            var attr = weapon.weaponAttr;
            if (attr == null ||
                (attr.weaponType is not (RangedWeaponType.ShotGun or RangedWeaponType.Pistol or
                    RangedWeaponType.Rifle or RangedWeaponType.Revolver)) ||
                (attr.feedingType is not (ItemAttr_RangedWeapon.FeedingType.Magazine or
                    ItemAttr_RangedWeapon.FeedingType.BuiltIn)))
                return false;

            var character = weapon.character;
            var weaponData = weapon.weaponData;
            if (character == null || weaponData == null) return false;
            var characterData = character.characterData;
            if (characterData == null || characterData.deadFlag || character.netDeadFlag) return false;

            var game = Plugin.GetGameController();
            if (game != null && game.weaponTestMode) return false;

            var key = new ReserveKey(panel.Pointer, text.Pointer, character.Pointer, characterData.Pointer,
                weapon.Pointer, weaponData.Pointer, attr.Pointer, NestedAmmoHelper.Key(ItemManager.instance),
                Plugin.IncludeMagazineAmmoInHud.Value, Plugin.EnableNestedAmmoFallback.Value, Plugin.HudMagazineAmmoStyle.Value);
            state = (text, character, weaponData, attr, key);
            return true;
        }

        private static bool TryParseLooseAmmo(string text, out int separator, out int looseAmmo)
        {
            separator = text?.IndexOf('/') ?? -1;
            looseAmmo = 0;
            if (string.IsNullOrEmpty(text)) return false;
            if (separator >= 0 && !int.TryParse(text.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out _))
                return false;

            return int.TryParse(text.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out looseAmmo);
        }

        private static void UpdateOverflow(Text text, bool split)
        {
            if (!split)
            {
                RestoreOverflow(text);
                return;
            }

            var current = text.horizontalOverflow;
            if (current == HorizontalWrapMode.Overflow) return;

            // 只记录本模组实际改动的组件，切回合并时恢复它原有的换行方式。
            text.horizontalOverflow = HorizontalWrapMode.Overflow;
            _overflowTextId = text.GetInstanceID();
            _overflowText = text;
            _originalOverflow = current;
        }

        private static void RestoreOverflow(Text text)
        {
            if (_overflowTextId == 0 || text == null || _overflowTextId != text.GetInstanceID())
                return;

            if (text.horizontalOverflow == HorizontalWrapMode.Overflow)
                text.horizontalOverflow = _originalOverflow;
            _overflowTextId = 0;
            _overflowText = null;
        }
    }
}
