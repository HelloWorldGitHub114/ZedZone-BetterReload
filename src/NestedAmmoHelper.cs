using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;
using NativeInventoryList = Il2CppSystem.Collections.Generic.List<InventoryData>;

namespace ZedZone.BetterReload
{
    /// <summary>
    /// 携带容器递归与多层套包弹药/弹匣统计工具，使用对象指针去重以保证与《更好的套包》无缝共存。
    /// </summary>
    internal static class NestedAmmoHelper
    {
        private const int MaxNestDepth = 12;
        private const int MaxMagazineFits = 2048;

        // 按帧缓存本地玩家 CharacterData 指针，O(1) 剔除全图 AI/GOAP NPC 钩子触发。
        private static int _localPlayerFrame = -1;
        private static IntPtr _localPlayerDataPtr;

        // 只缓存物品定义的判断结果。库存、弹量和 IL2CPP 对象仍以本次调用为准。
        private static IntPtr _itemManagerPtr;
        private static readonly Dictionary<int, bool> _ammoIdCache = new Dictionary<int, bool>();
        private static readonly Dictionary<int, bool> _magazineIdCache = new Dictionary<int, bool>();
        private static readonly Dictionary<(int magItemId, IntPtr weaponAttrPtr), bool> _magFitCache =
            new Dictionary<(int magItemId, IntPtr weaponAttrPtr), bool>();

        private sealed class InventoryScratch
        {
            internal readonly List<InventoryData> Inventories = new List<InventoryData>();
            internal readonly HashSet<IntPtr> Visited = new HashSet<IntPtr>();
            internal readonly HashSet<IntPtr> Seen = new HashSet<IntPtr>();
            internal bool InUse;
        }

        [ThreadStatic]
        private static InventoryScratch _scratch;

        internal static IntPtr Key(Il2CppObjectBase obj)
        {
            return obj == null ? IntPtr.Zero : obj.Pointer;
        }

        /// <summary>
        /// 按帧缓存判定当前 CharacterData 是否属于本地玩家，避免 AI NPC 频繁触发子背包扫描。
        /// 本地玩家尚未绑定时允许本帧后续重试，并在角色切换时主动失效。
        /// </summary>
        internal static bool IsLocalPlayerCharacterData(CharacterData characterData)
        {
            if (characterData == null) return false;
            IntPtr ptr = characterData.Pointer;
            if (ptr == IntPtr.Zero) return false;

            int frame = Time.frameCount;
            if (frame != _localPlayerFrame || _localPlayerDataPtr == IntPtr.Zero)
            {
                var player = Plugin.GetGameController()?.playerCharacter;
                var localData = player != null ? player.characterData : null;
                IntPtr localPtr = localData != null ? localData.Pointer : IntPtr.Zero;
                _localPlayerDataPtr = localPtr;
                _localPlayerFrame = localPtr != IntPtr.Zero ? frame : -1;
            }

            return _localPlayerDataPtr != IntPtr.Zero && ptr == _localPlayerDataPtr;
        }

        internal static void InvalidateLocalPlayerCache()
        {
            _localPlayerFrame = -1;
            _localPlayerDataPtr = IntPtr.Zero;
        }

        internal static void ClearAllCaches()
        {
            ClearMetadataCache();
            InvalidateLocalPlayerCache();
            _itemManagerPtr = IntPtr.Zero;
        }

        /// <summary>
        /// 收集角色携带的所有容器（主背包、穿戴装备容器及任意深度的子背包），按指针去重。
        /// </summary>
        internal static List<InventoryData> CollectCarriedInventories(CharacterData characterData)
        {
            var result = new List<InventoryData>();
            if (characterData != null)
                CollectCarriedInventories(GetCarriedList(characterData), characterData, result, new HashSet<IntPtr>());
            return result;
        }

        private static NativeInventoryList GetCarriedList(CharacterData characterData)
        {
            try { return characterData.GetCarriedInventoryList(); }
            catch (Exception ex)
            {
                Plugin.LogOnce("collect-carried", ex);
                return null;
            }
        }

        private static void CollectCarriedInventories(
            NativeInventoryList carried,
            CharacterData characterData,
            List<InventoryData> result,
            HashSet<IntPtr> visited)
        {
            if (carried != null)
            {
                for (int i = 0, count = carried.Count; i < count; i++)
                    CollectInventoryRecursive(carried[i], result, visited, 0);
            }

            if (result.Count == 0)
                CollectInventoryRecursive(characterData.inventoryData, result, visited, 0);
        }

        private static void CollectInventoryRecursive(
            InventoryData inv,
            List<InventoryData> result,
            HashSet<IntPtr> visited,
            int depth)
        {
            if (inv == null || depth > MaxNestDepth) return;
            IntPtr ptr = Key(inv);
            if (ptr == IntPtr.Zero || !visited.Add(ptr)) return;

            result.Add(inv);

            var items = inv.itemList;
            if (items == null) return;

            for (int i = 0, count = items.Count; i < count; i++)
            {
                var child = items[i]?.inventoryData;
                if (child != null)
                    CollectInventoryRecursive(child, result, visited, depth + 1);
            }
        }

        private static InventoryScratch RentScratch()
        {
            var scratch = _scratch ??= new InventoryScratch();
            // 库存查询可能被其他补丁重入，内层调用不能清空外层正在用的集合。
            if (scratch.InUse)
                return new InventoryScratch();
            scratch.InUse = true;
            return scratch;
        }

        private static void ReturnScratch(InventoryScratch scratch)
        {
            scratch.Inventories.Clear();
            scratch.Visited.Clear();
            scratch.Seen.Clear();
            scratch.InUse = false;
        }

        internal static void ClearMetadataCache()
        {
            _ammoIdCache.Clear();
            _magazineIdCache.Clear();
            _magFitCache.Clear();
        }

        private static ItemManager GetItemManager()
        {
            var itemMgr = ItemManager.instance;
            IntPtr ptr = Key(itemMgr);
            if (ptr != _itemManagerPtr)
            {
                ClearMetadataCache();
                _itemManagerPtr = ptr;
            }
            return itemMgr;
        }

        internal static bool IsAmmoItemId(int itemId)
        {
            if (itemId <= 0) return false;
            var itemMgr = GetItemManager();
            if (itemMgr == null) return false;

            if (!_ammoIdCache.TryGetValue(itemId, out bool isAmmo))
            {
                var attr = itemMgr.GetItemAttrById(itemId);
                isAmmo = attr != null && attr.itemType == ItemType.Ammo;
                _ammoIdCache[itemId] = isAmmo;
            }
            return isAmmo;
        }

        /// <summary>
        /// 向原版结果列表补充全部随身携带容器（含任意层级子背包与独立装备容器）中的同 ID 弹药。
        /// CharacterData.GetCarriedInventoryList 已返回父先子后的展开容器列表，单趟遍历并按物品指针与原版结果去重。
        /// </summary>
        internal static int AppendNestedAmmoItems(
            CharacterData characterData,
            int itemId,
            Il2CppSystem.Collections.Generic.List<ItemData> result)
        {
            if (!IsAmmoItemId(itemId) || characterData == null || result == null)
                return 0;

            var carried = GetCarriedList(characterData);
            var scratch = RentScratch();
            try
            {
                var visited = scratch.Visited;
                var seen = scratch.Seen;
                bool seenInitialized = false;
                bool hasCarried = false;
                int added = 0;

                if (carried != null)
                {
                    for (int i = 0, count = carried.Count; i < count; i++)
                    {
                        var inv = carried[i];
                        if (inv == null) continue;
                        hasCarried = true;
                        added += CollectAmmoRecursive(inv, itemId, result, visited, seen, ref seenInitialized, 0);
                    }
                }

                if (!hasCarried && characterData.inventoryData != null)
                    added += CollectAmmoRecursive(characterData.inventoryData, itemId, result, visited, seen, ref seenInitialized, 0);

                return added;
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        private static int CollectAmmoRecursive(
            InventoryData inv,
            int itemId,
            Il2CppSystem.Collections.Generic.List<ItemData> result,
            HashSet<IntPtr> visited,
            HashSet<IntPtr> seen,
            ref bool seenInitialized,
            int depth)
        {
            if (inv == null || depth > MaxNestDepth) return 0;
            IntPtr invPtr = Key(inv);
            if (invPtr == IntPtr.Zero || !visited.Add(invPtr)) return 0;

            var items = inv.itemList;
            if (items == null) return 0;

            int added = 0;
            for (int i = 0, count = items.Count; i < count; i++)
            {
                var item = items[i];
                if (item == null) continue;

                if (item.itemId == itemId && item.itemNumberFloat > 0f)
                {
                    if (!seenInitialized)
                    {
                        for (int r = 0, rCount = result.Count; r < rCount; r++)
                        {
                            IntPtr ep = Key(result[r]);
                            if (ep != IntPtr.Zero) seen.Add(ep);
                        }
                        seenInitialized = true;
                    }

                    IntPtr ptr = Key(item);
                    if (ptr != IntPtr.Zero && seen.Add(ptr))
                    {
                        result.Add(item);
                        added++;
                    }
                }

                var child = item.inventoryData;
                if (child != null && depth < MaxNestDepth)
                {
                    added += CollectAmmoRecursive(child, itemId, result, visited, seen, ref seenInitialized, depth + 1);
                }
            }

            return added;
        }

        /// <summary>
        /// 在角色所有携带容器（含多层子背包）中查找指定物品所在的归属容器。
        /// </summary>
        internal static InventoryData FindOwnerInventoryRecursive(CharacterData characterData, ItemData target)
        {
            if (characterData == null || target == null) return null;

            IntPtr targetPtr = Key(target);
            if (targetPtr == IntPtr.Zero) return null;

            var scratch = RentScratch();
            try
            {
                var carried = GetCarriedList(characterData);
                bool hasCarried = false;
                if (carried != null)
                {
                    for (int i = 0, count = carried.Count; i < count; i++)
                    {
                        var top = carried[i];
                        if (top == null) continue;
                        hasCarried = true;
                        var found = FindOwnerInSubtree(top, targetPtr, scratch.Visited, 0);
                        if (found != null) return found;
                    }
                }

                if (!hasCarried)
                    return FindOwnerInSubtree(characterData.inventoryData, targetPtr, scratch.Visited, 0);

                return null;
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        private static InventoryData FindOwnerInSubtree(
            InventoryData inv,
            IntPtr targetPtr,
            HashSet<IntPtr> visited,
            int depth)
        {
            if (inv == null || depth > MaxNestDepth) return null;
            IntPtr ptr = Key(inv);
            if (ptr == IntPtr.Zero || !visited.Add(ptr)) return null;

            var items = inv.itemList;
            if (items == null) return null;

            for (int i = 0, count = items.Count; i < count; i++)
            {
                var item = items[i];
                if (item == null) continue;
                if (Key(item) == targetPtr) return inv;

                var child = item.inventoryData;
                if (child != null)
                {
                    var found = FindOwnerInSubtree(child, targetPtr, visited, depth + 1);
                    if (found != null) return found;
                }
            }

            return null;
        }

        /// <summary>
        /// 判断目标容器是否属于角色当前携带的容器树（含多层子背包）。
        /// </summary>
        internal static bool IsCarriedInventory(CharacterData characterData, InventoryData targetInventory)
        {
            if (characterData == null || targetInventory == null) return false;

            IntPtr targetPtr = Key(targetInventory);
            if (targetPtr == IntPtr.Zero) return false;

            var scratch = RentScratch();
            try
            {
                var carried = GetCarriedList(characterData);
                bool hasCarried = false;
                if (carried != null)
                {
                    for (int i = 0, count = carried.Count; i < count; i++)
                    {
                        var top = carried[i];
                        if (top == null) continue;
                        hasCarried = true;
                        if (ContainsInventoryInSubtree(top, targetPtr, scratch.Visited, 0))
                            return true;
                    }
                }

                return !hasCarried && ContainsInventoryInSubtree(characterData.inventoryData, targetPtr, scratch.Visited, 0);
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        private static bool ContainsInventoryInSubtree(
            InventoryData inv,
            IntPtr targetPtr,
            HashSet<IntPtr> visited,
            int depth)
        {
            if (inv == null || depth > MaxNestDepth) return false;
            IntPtr ptr = Key(inv);
            if (ptr == IntPtr.Zero || !visited.Add(ptr)) return false;
            if (ptr == targetPtr) return true;

            var items = inv.itemList;
            if (items == null) return false;

            for (int i = 0, count = items.Count; i < count; i++)
            {
                var child = items[i]?.inventoryData;
                if (child != null && ContainsInventoryInSubtree(child, targetPtr, visited, depth + 1))
                    return true;
            }

            return false;
        }

        /// <summary>
        /// 当原版 RemoveItemFromCharacter 只查一层导致未能扣掉子背包弹药时，定位其真实归属容器并移除。
        /// </summary>
        internal static bool TryRemoveNestedItem(CharacterData characterData, ItemData target, bool executeOnChange)
        {
            var owner = FindOwnerInventoryRecursive(characterData, target);
            return owner != null && owner.RemoveItem(target, executeOnChange);
        }

        /// <summary>
        /// 单趟递归统计角色所有随身容器（含多层套包）中兼容指定武器的备用弹匣内已装填的子弹总数（按指针去重）。
        /// </summary>
        internal static int CountCompatibleMagazineAmmo(BasicCharacterController character, ItemAttr_RangedWeapon weaponAttr)
        {
            if (weaponAttr == null || weaponAttr.feedingType != ItemAttr_RangedWeapon.FeedingType.Magazine ||
                character == null)
                return 0;

            var characterData = character.characterData;
            var itemMgr = GetItemManager();
            if (characterData == null || itemMgr == null) return 0;

            var scratch = RentScratch();
            try
            {
                int total = 0;
                IntPtr weaponAttrPtr = weaponAttr.Pointer;
                var carried = GetCarriedList(characterData);
                bool hasCarried = false;

                if (carried != null)
                {
                    for (int i = 0, count = carried.Count; i < count; i++)
                    {
                        var top = carried[i];
                        if (top == null) continue;
                        hasCarried = true;
                        total += CountCompatibleMagazineAmmoRecursive(top, itemMgr, weaponAttr, weaponAttrPtr, scratch.Visited, scratch.Seen, 0);
                    }
                }

                if (!hasCarried)
                {
                    total += CountCompatibleMagazineAmmoRecursive(characterData.inventoryData, itemMgr, weaponAttr, weaponAttrPtr, scratch.Visited, scratch.Seen, 0);
                }

                return total;
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }

        private static int CountCompatibleMagazineAmmoRecursive(
            InventoryData inv,
            ItemManager itemMgr,
            ItemAttr_RangedWeapon weaponAttr,
            IntPtr weaponAttrPtr,
            HashSet<IntPtr> visited,
            HashSet<IntPtr> seen,
            int depth)
        {
            if (inv == null || depth > MaxNestDepth) return 0;
            IntPtr invPtr = Key(inv);
            if (invPtr == IntPtr.Zero || !visited.Add(invPtr)) return 0;

            var items = inv.itemList;
            if (items == null) return 0;

            int total = 0;
            for (int i = 0, count = items.Count; i < count; i++)
            {
                var item = items[i];
                if (item == null) continue;

                if (IsCompatibleMagazine(itemMgr, item.itemId, weaponAttr, weaponAttrPtr))
                {
                    IntPtr ptr = Key(item);
                    if (ptr != IntPtr.Zero && seen.Add(ptr))
                    {
                        int loaded = ItemData.GetMagazineAmmoNumber(item);
                        if (loaded > 0)
                            total += loaded;
                    }
                }

                var child = item.inventoryData;
                if (child != null && depth < MaxNestDepth)
                {
                    total += CountCompatibleMagazineAmmoRecursive(child, itemMgr, weaponAttr, weaponAttrPtr, visited, seen, depth + 1);
                }
            }

            return total;
        }

        private static bool IsCompatibleMagazine(
            ItemManager itemMgr, int itemId, ItemAttr_RangedWeapon weaponAttr, IntPtr weaponAttrPtr)
        {
            ItemAttr attr = null;
            if (!_magazineIdCache.TryGetValue(itemId, out bool isMagazine))
            {
                attr = itemMgr.GetItemAttrById(itemId);
                isMagazine = attr != null && attr.itemType == ItemType.Magazine;
                _magazineIdCache[itemId] = isMagazine;
            }
            if (!isMagazine) return false;

            var key = (itemId, weaponAttrPtr);
            if (!_magFitCache.TryGetValue(key, out bool fits))
            {
                var magazineAttr = (attr ?? itemMgr.GetItemAttrById(itemId))?.TryCast<ItemAttr_Magazine>();
                fits = magazineAttr != null && magazineAttr.IsMagazineFit(weaponAttr);
                if (_magFitCache.Count >= MaxMagazineFits)
                    _magFitCache.Clear();
                _magFitCache[key] = fits;
            }
            return fits;
        }

        /// <summary>
        /// 压弹结束后对所有携带容器执行空弹药清理，防止子背包内残留 0 发空栈。
        /// </summary>
        internal static void CleanEmptyAmmoInAllCarried(CharacterData characterData)
        {
            if (characterData == null) return;

            var scratch = RentScratch();
            try
            {
                var inventories = scratch.Inventories;
                CollectCarriedInventories(GetCarriedList(characterData), characterData, inventories, scratch.Visited);
                for (int i = 0; i < inventories.Count; i++)
                {
                    try
                    {
                        inventories[i].RemoveEmptyAmmo();
                    }
                    catch (Exception ex)
                    {
                        Plugin.LogOnce("clean-empty-ammo", ex);
                    }
                }
            }
            finally
            {
                ReturnScratch(scratch);
            }
        }
    }
}
