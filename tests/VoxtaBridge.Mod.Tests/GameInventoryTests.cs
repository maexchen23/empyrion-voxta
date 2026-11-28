using System.Collections.Generic;
using System.Linq;
using System.Text;
using VoxtaBridge;
using Xunit;

namespace VoxtaBridge.Mod.Tests;

// Fakes with the shapes of the game's player inventory (single player), see GameInventory.
public struct FakeItemStack
{
    public int id, count;
    public byte slotIdx;
}

public class FakeSlot
{
    public FakeItemStack Stack;
    public FakeSlot() { }
    public FakeSlot(FakeItemStack s) { Stack = s; }
    public bool IsEmpty => Stack.count == 0;
    public FakeItemStack Build(int slot) => new FakeItemStack { id = Stack.id, count = Stack.count, slotIdx = (byte)slot };
}

public class FakeBag
{
    FakeSlot[] slots = Enumerable.Range(0, 4).Select(_ => new FakeSlot()).ToArray();
    public FakeSlot[] Slots() => slots;
    public void Write(FakeSlot[] all, bool notify) => slots = all;
    public int Count(int id) => slots.Where(s => s.Stack.id == id).Sum(s => s.Stack.count);
    public List<FakeItemStack> Read() => slots.Select((s, i) => (s, i)).Where(x => !x.s.IsEmpty).Select(x => x.s.Build(x.i)).ToList();
}

public class FakeToolbar
{
    public FakeSlot[] Slots = new FakeSlot[10];
    public virtual void Write(FakeSlot[] all) => Slots = all;
    public FakeSlot[] Copy(bool withHand, bool clone) => Slots;
    public List<FakeItemStack> Read() => Slots.Take(9).Select((s, i) => (s, i)).Where(x => x.s != null && !x.s.IsEmpty).Select(x => x.s.Build(x.i)).ToList();
}

public class FakeToolbarSub : FakeToolbar
{
    public override void Write(FakeSlot[] all) => base.Write(all);
}

public abstract class FakeHelper
{
    public FakeToolbar other = new FakeToolbar(); // a second field of the toolbar type: only the IL tells which one is used
    public FakeToolbar toolbar = new FakeToolbarSub();
    public FakeBag bag = new FakeBag();
}

public class FakePlayerObject : FakeHelper { }

public class FakePlayerWrapper
{
    readonly object player = new FakePlayerObject();
    public object Raw => player;
    public List<FakeItemStack> Bag => ((FakeHelper)player).bag.Read();
    public List<FakeItemStack> Toolbar => ((FakeHelper)player).toolbar.Read();
}

public class GameInventoryTests
{
    [Fact]
    public void ResolvesTheFieldsTheGettersUse()
    {
        var acc = GameInventory.Resolve(typeof(FakePlayerWrapper), typeof(FakeItemStack));
        Assert.Equal("player", acc.PlayerField.Name);
        Assert.Equal("bag", acc.BagField.Name);
        Assert.Equal("toolbar", acc.ToolbarField.Name); // not "other", although both have the same type
        Assert.Equal(typeof(FakeSlot), acc.StackType);
        Assert.Equal("Write", acc.BagWrite.Name);
        Assert.Equal("Slots", acc.BagSlots.Name);
        Assert.Equal("Write", acc.ToolbarWrite.Name);
        Assert.Equal("Read", acc.BagRead.Name);
    }

    [Fact]
    public void WritesThroughTheResolvedMembers()
    {
        var acc = GameInventory.Resolve(typeof(FakePlayerWrapper), typeof(FakeItemStack));
        var w = new FakePlayerWrapper();
        var owner = acc.PlayerField.GetValue(w);
        var bag = acc.BagField.GetValue(owner);
        var size = ((System.Array)acc.BagSlots.Invoke(bag, null)!).Length;
        var arr = System.Array.CreateInstance(acc.StackType, size);
        for (int i = 0; i < size; i++) arr.SetValue(acc.EmptyCtor.Invoke(null), i);
        arr.SetValue(acc.StackCtor.Invoke(new object[] { new FakeItemStack { id = 7, count = 3 } }), 2);
        acc.BagWrite.Invoke(bag, new object[] { arr, false });
        var read = w.Bag;
        Assert.Single(read);
        Assert.Equal(7, read[0].id);
        Assert.Equal(2, read[0].slotIdx);

        var tb = new FakeSlot[10];
        for (int i = 0; i < 10; i++) tb[i] = new FakeSlot();
        tb[4] = new FakeSlot(new FakeItemStack { id = 9, count = 1 });
        acc.ToolbarWrite.Invoke(acc.ToolbarField.GetValue(owner), new object[] { tb });
        Assert.Equal(4, w.Toolbar.Single().slotIdx);
    }

    [Fact]
    public void ExplainsAMissingGetter()
    {
        var e = Assert.Throws<System.Exception>(() => GameInventory.Resolve(typeof(FakeSlot), typeof(FakeItemStack)));
        Assert.Contains("Bag getter", e.Message);
    }

    [Fact]
    public void PlaceSlots_KeepsFreeSlotsAndFillsTheRest()
    {
        // stack 0 wants 1, stack 1 wants 1 too (taken), stack 2 wants 9 (out of range)
        Assert.Equal(new[] { 1, 0, 2 }, GameInventory.PlaceSlots(new[] { 1, 1, 9 }, 4));
    }

    [Fact]
    public void PlaceSlots_NullWhenFull()
    {
        Assert.Null(GameInventory.PlaceSlots(new[] { 0, 1, 2 }, 2));
        Assert.Equal(new int[0], GameInventory.PlaceSlots(new int[0], 0));
    }

    [Fact]
    public void WalkIl_SkipsOperands()
    {
        // ldc.i4 0x7B7B7B7B (operand bytes look like ldfld) ; ret
        var il = new byte[] { 0x20, 0x7B, 0x7B, 0x7B, 0x7B, 0x2A };
        var ops = GameInventory.WalkIl(il).Select(x => x.op.Name).ToList();
        Assert.Equal(new[] { "ldc.i4", "ret" }, ops);
    }

    [Fact]
    public void ScenarioCandidates_FromGameDat()
    {
        // what a dedicated server's game.dat holds: binary bytes around the scenario name and the game version
        var dat = new byte[] { 1, 0, 15 }.Concat(Encoding.ASCII.GetBytes("Reforged Eden 2")).Concat(new byte[] { 0, 8 })
            .Concat(Encoding.ASCII.GetBytes("v1.20.1p")).Concat(new byte[] { 2 }).Concat(Encoding.ASCII.GetBytes("3143225812")).ToArray();
        var c = SaveGameFiles.ScenarioCandidates(dat, "/games/steamapps/common/Empyrion - Galactic Survival/Content");
        Assert.Equal("/games/steamapps/common/Empyrion - Galactic Survival/Content/Scenarios/Reforged Eden 2", c[0]);
        Assert.Contains("/games/steamapps/workshop/content/383120/3143225812", c);
        Assert.DoesNotContain(c, x => x.EndsWith("/workshop/content/383120/v1.20.1p"));
    }
}
