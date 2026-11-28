using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace VoxtaBridge
{
    /// <summary>
    /// Finds the game's PDA state without obfuscated names (single player; see SpPda.cs). Pure reflection, so the offline
    /// check tool runs the same lookup against a game DLL:
    /// - PDA root: the first parameterless static getter the API's <c>IPda.Activate</c> calls (PdaBridge's IL);
    /// - manager: the root's one field whose type has exactly one <c>Eleon.Pda.ChapterState</c> field (active chapter) and
    ///   exactly one <c>List&lt;ChapterState&gt;</c> field (every chapter's state; ExecCount counts completions);
    /// - chapter data by id: what <c>new ChapterState(int)</c> calls, a static getter, then <c>ChapterData (int)</c>.
    /// </summary>
    public static class GamePda
    {
        public sealed class Access
        {
            public MethodInfo RootGetter, DbGetter, DbLookup;
            public FieldInfo ManagerField, ActiveField, StatesField;
            public FieldInfo StateId, StateDummy, StateExecCount;

            public string Describe() =>
                $"root {RootGetter.DeclaringType?.Name}.{RootGetter.Name}, manager {ManagerField.FieldType.Name} (active {ActiveField.Name}, states {StatesField.Name}), " +
                $"chapters {DbGetter.DeclaringType?.Name}.{DbLookup.Name}";
        }

        const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        /// <summary>Throws with a readable reason when a step is missing or ambiguous.</summary>
        public static Access Resolve(Type pdaBridge, Type chapterState, Type chapterData)
        {
            var activate = pdaBridge.GetMethod("Activate", BindingFlags.Public | BindingFlags.Instance) ?? throw new Exception("IPda.Activate not found");
            var rootGetter = FirstStaticGetter(activate) ?? throw new Exception("PDA root getter not found");
            var listType = typeof(List<>).MakeGenericType(chapterState);
            var managers = AllFields(rootGetter.ReturnType).Where(f =>
                AllFields(f.FieldType).Count(x => x.FieldType == chapterState) == 1 &&
                AllFields(f.FieldType).Count(x => x.FieldType == listType) == 1).ToList();
            if (managers.Count != 1) throw new Exception($"{managers.Count} PDA manager candidates");
            var mt = managers[0].FieldType;

            var ctor = chapterState.GetConstructor(new[] { typeof(int) }) ?? throw new Exception("ChapterState(int) not found");
            var dbGetter = FirstStaticGetter(ctor) ?? throw new Exception("chapter database getter not found");
            var lookup = Calls(ctor).OfType<MethodInfo>().FirstOrDefault(m => !m.IsStatic && m.ReturnType == chapterData
                && m.GetParameters().Length == 1 && m.GetParameters()[0].ParameterType == typeof(int)) ?? throw new Exception("chapter lookup not found");
            if (!lookup.DeclaringType.IsAssignableFrom(dbGetter.ReturnType)) throw new Exception("chapter lookup and database getter don't match");

            return new Access
            {
                RootGetter = rootGetter, ManagerField = managers[0],
                ActiveField = AllFields(mt).Single(x => x.FieldType == chapterState),
                StatesField = AllFields(mt).Single(x => x.FieldType == listType),
                DbGetter = dbGetter, DbLookup = lookup,
                StateId = chapterState.GetField("Id") ?? throw new Exception("ChapterState.Id not found"),
                StateDummy = chapterState.GetField("Dummy") ?? throw new Exception("ChapterState.Dummy not found"),
                StateExecCount = chapterState.GetField("ExecCount") ?? throw new Exception("ChapterState.ExecCount not found"),
            };
        }

        /// <summary>
        /// The fields of a player class that hold a PDA manager. In single player the game puts the local player's chapter
        /// state there; the root's manager stays empty. Exactly one is expected.
        /// </summary>
        public static List<FieldInfo> ManagerFields(Type playerClass, Access access) =>
            AllFields(playerClass).Where(f => f.FieldType == access.ManagerField.FieldType).ToList();

        static IEnumerable<FieldInfo> AllFields(Type t)
        {
            for (; t != null && t != typeof(object); t = t.BaseType)
                foreach (var f in t.GetFields(Inst | BindingFlags.DeclaredOnly)) yield return f;
        }

        /// <summary>The methods a method body calls, in order.</summary>
        static IEnumerable<MethodBase> Calls(MethodBase m)
        {
            var il = m.GetMethodBody()?.GetILAsByteArray();
            if (il == null) yield break;
            foreach (var (op, token) in GameInventory.WalkIl(il))
                if (op == OpCodes.Call || op == OpCodes.Callvirt)
                {
                    MethodBase target = null;
                    try { target = m.Module.ResolveMethod(token); } catch { }
                    if (target != null) yield return target;
                }
        }

        /// <summary>The first parameterless static method returning a class that <paramref name="m"/> calls (a singleton getter).</summary>
        static MethodInfo FirstStaticGetter(MethodBase m) =>
            Calls(m).OfType<MethodInfo>().FirstOrDefault(c => c.IsStatic && c.GetParameters().Length == 0 && c.ReturnType.IsClass && c.ReturnType != typeof(string));
    }
}
