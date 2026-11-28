using System.Collections.Generic;
using VoxtaBridge;
using Xunit;
using C = VoxtaBridge.PdaTracker.Change;

namespace VoxtaBridge.Mod.Tests;

public class PdaTrackerTests
{
    static Dictionary<int, int> Counts(params (int id, int n)[] c)
    {
        var d = new Dictionary<int, int>();
        foreach (var (id, n) in c) d[id] = n;
        return d;
    }

    [Fact]
    public void Baseline_reports_only_the_running_chapter()
    {
        var t = new PdaTracker();
        Assert.Equal(new List<(int, C)> { (7, C.Activated) }, t.Update(7, Counts((7, 0), (3, 2))));
        Assert.Empty(new PdaTracker().Update(0, Counts((3, 2))));
    }

    [Fact]
    public void Activation_completion_and_next_chapter()
    {
        var t = new PdaTracker();
        t.Update(0, Counts((3, 1)));
        Assert.Equal(new List<(int, C)> { (5, C.Activated) }, t.Update(5, Counts((3, 1), (5, 0))));
        Assert.Empty(t.Update(5, Counts((3, 1), (5, 0))));
        // 5 completes and 6 starts in the same poll: completed, not deactivated
        Assert.Equal(new List<(int, C)> { (5, C.Completed), (6, C.Activated) }, t.Update(6, Counts((3, 1), (5, 1), (6, 0))));
    }

    [Fact]
    public void Switching_off_without_completing_is_a_deactivation()
    {
        var t = new PdaTracker();
        t.Update(5, Counts((5, 0)));
        Assert.Equal(new List<(int, C)> { (5, C.Deactivated) }, t.Update(0, Counts((5, 0))));
    }

    [Fact]
    public void Completion_while_still_active_and_repeats()
    {
        var t = new PdaTracker();
        t.Update(5, Counts((5, 0)));
        Assert.Equal(new List<(int, C)> { (5, C.Completed) }, t.Update(5, Counts((5, 1))));
        Assert.Empty(t.Update(0, Counts((5, 1)))); // stops after completing: no deactivation
        Assert.Equal(new List<(int, C)> { (5, C.Activated) }, t.Update(5, Counts((5, 1))));
        Assert.Equal(new List<(int, C)> { (5, C.Completed) }, t.Update(5, Counts((5, 2))));
    }

    [Fact]
    public void An_empty_pda_is_no_baseline_and_forgets_nothing()
    {
        var t = new PdaTracker();
        Assert.Empty(t.Update(0, Counts()));
        Assert.Empty(t.Update(0, Counts((3, 2)))); // loaded: this is the baseline
        Assert.Empty(t.Update(0, Counts()));       // reloading
        Assert.Empty(t.Update(0, Counts((3, 2))));
    }

    [Fact]
    public void A_chapter_that_appears_already_completed_counts()
    {
        var t = new PdaTracker();
        t.Update(0, Counts((3, 0)));
        Assert.Equal(new List<(int, C)> { (9, C.Completed) }, t.Update(0, Counts((9, 1))));
    }
}
