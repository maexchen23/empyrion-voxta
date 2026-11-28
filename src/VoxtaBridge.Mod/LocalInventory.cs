using System;
using System.Collections.Generic;
using System.Linq;
using Eleon.Modding;

namespace VoxtaBridge
{
    /// <summary>
    /// Single player: writing the local player's bag and toolbar (API1's Request_Player_SetInventory doesn't exist there).
    /// The objects and methods are found by <see cref="GameInventory"/>; the writes are the ones the game itself makes when
    /// a playfield instance takes the inventory away on entry and gives it back on exit (toolbar: 10 entries, entry 9 is the
    /// hand slot and is skipped; bag: all slots). Game thread only.
    /// </summary>
    public partial class BridgeMod
    {
        const int ToolbarSlotCount = 9, ToolbarArrayLength = 10;

        static GameInventory.Access invAccess;
        static string invAccessError;

        /// <summary>Game thread: replace the local player's toolbar and bag. Null = written, else why not.</summary>
        static string WriteLocalInventory(int playerId, ItemStack[] toolbar, ItemStack[] bag)
        {
            if (config?.SinglePlayerInventoryWrites == false)
                return "Changing the player's inventory is switched off (SinglePlayerInventoryWrites=false).";
            var p = LocalPlayerFor(playerId);
            if (p == null) return "Only the local player's inventory can be changed in single player.";
            if (invAccess == null && invAccessError == null)
            {
                try
                {
                    invAccess = GameInventory.Resolve(p.GetType(), typeof(ItemStack));
                    Log("sp inventory access: " + invAccess.Describe());
                }
                catch (Exception e) { invAccessError = e.Message; Log("sp inventory access not found: " + e.Message); }
            }
            var acc = invAccess;
            if (acc == null) return "The player's inventory can't be changed in this game version: " + invAccessError;

            var owner = acc.PlayerField.GetValue(p);
            if (owner == null) return "The player's game object is not available.";
            var bagObj = acc.BagField.GetValue(owner);
            var toolbarObj = acc.ToolbarField.GetValue(owner);
            if (bagObj == null || toolbarObj == null) return "The player's inventory objects are not available.";

            var slots = acc.BagSlots.Invoke(bagObj, null) as Array;
            if (slots == null || slots.Length == 0) return "The player's bag has no slots.";

            var bagArray = Arrange(acc, bag, slots.Length, slots.Length);
            if (bagArray == null) return $"The stacks don't fit into the bag's {slots.Length} slots.";
            var toolbarArray = Arrange(acc, toolbar, ToolbarSlotCount, ToolbarArrayLength);
            if (toolbarArray == null) return $"The stacks don't fit into the toolbar's {ToolbarSlotCount} slots.";

            acc.ToolbarWrite.Invoke(toolbarObj, new object[] { toolbarArray });
            acc.BagWrite.Invoke(bagObj, new object[] { bagArray, false });
            Log($"sp inventory written: toolbar {Real(toolbar).Count} stacks, bag {Real(bag).Count} stacks (bag size {slots.Length})");
            return null;
        }

        static List<ItemStack> Real(ItemStack[] stacks) => (stacks ?? new ItemStack[0]).Where(s => s.id != 0 && s.count > 0).ToList();

        /// <summary>Stacks into an array of the game's stack type (<see cref="GameInventory.PlaceSlots"/>); null when they don't fit.</summary>
        static Array Arrange(GameInventory.Access acc, ItemStack[] stacks, int size, int arrayLength)
        {
            var real = Real(stacks);
            var at = GameInventory.PlaceSlots(real.Select(s => (int)s.slotIdx).ToList(), size);
            if (at == null) return null;
            var arr = Array.CreateInstance(acc.StackType, arrayLength);
            for (int i = 0; i < arrayLength; i++) arr.SetValue(acc.EmptyCtor.Invoke(null), i);
            for (int k = 0; k < real.Count; k++)
            {
                var st = real[k];
                st.slotIdx = (byte)at[k];
                arr.SetValue(acc.StackCtor.Invoke(new object[] { st }), at[k]);
            }
            return arr;
        }
    }
}
