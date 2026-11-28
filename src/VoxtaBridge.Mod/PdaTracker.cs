using System.Collections.Generic;

namespace VoxtaBridge
{
    /// <summary>
    /// Single player: turns polled PDA state into the chapter events a server sends through API1
    /// (Event_PdaStateChange: activated / deactivated / completed), so the same handler can process them.
    /// Input per poll: the id of the active chapter (0 = none) and every chapter's completion count (the game raises
    /// ChapterState.ExecCount when a chapter completes). The first poll is the baseline: no completions are reported for
    /// it, but a chapter already running is reported as activated (a fight in a freshly loaded save is still followed).
    /// A chapter that completed is not also reported as deactivated when it stops being the active one, in the same poll
    /// or later (a server reports such a chapter as completed; "deactivated" would overwrite that).
    /// A poll with no chapter state at all (PDA still loading or reloading) is no baseline and keeps the known counts,
    /// so chapters completed earlier are not reported again when the states are back.
    /// </summary>
    public sealed class PdaTracker
    {
        public enum Change { Activated, Deactivated, Completed }

        int active;
        bool activeCompleted; // the active chapter completed since it was activated (its end is not a deactivation)
        Dictionary<int, int> counts;

        public List<(int chapter, Change change)> Update(int activeId, IReadOnlyDictionary<int, int> execCounts)
        {
            var result = new List<(int, Change)>();
            var empty = activeId == 0 && execCounts.Count == 0;
            if (counts == null)
            {
                if (empty) return result;
                counts = Copy(execCounts);
                active = activeId;
                if (activeId != 0) result.Add((activeId, Change.Activated));
                return result;
            }

            var completed = new HashSet<int>();
            foreach (var kv in execCounts)
            {
                counts.TryGetValue(kv.Key, out var before);
                if (kv.Value > before) { result.Add((kv.Key, Change.Completed)); completed.Add(kv.Key); }
            }
            if (!empty) counts = Copy(execCounts);
            if (completed.Contains(active)) activeCompleted = true;

            if (activeId != active)
            {
                if (active != 0 && !activeCompleted) result.Add((active, Change.Deactivated));
                if (activeId != 0) result.Add((activeId, Change.Activated));
                active = activeId;
                activeCompleted = false;
            }
            return result;
        }

        static Dictionary<int, int> Copy(IReadOnlyDictionary<int, int> d)
        {
            var c = new Dictionary<int, int>(d.Count);
            foreach (var kv in d) c[kv.Key] = kv.Value;
            return c;
        }
    }
}
