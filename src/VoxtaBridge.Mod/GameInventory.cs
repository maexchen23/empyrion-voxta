using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;

namespace VoxtaBridge
{
    /// <summary>
    /// Finds the game objects behind the mod API's player inventory (single player), without obfuscated names.
    ///
    /// The API wrapper's Bag / Toolbar getters compile to <c>ldarg.0; ldfld player; castclass; ldfld &lt;inventory&gt;;
    /// callvirt &lt;list getter&gt;; ret</c>. Their IL gives the wrapper's player field, the inventory fields and their read
    /// methods. On the inventory types (stack type S: constructor S(item stack), used in their array parameters):
    /// - bag: exactly one method void (S[], bool) = replace all slots, exactly one method S[] () = the slots;
    /// - toolbar: exactly one method void (S[]) = replace the slots (array index = slot).
    /// Pure reflection; the item stack type is a parameter so tests can use their own.
    /// </summary>
    public static class GameInventory
    {
        public sealed class Access
        {
            public FieldInfo PlayerField, BagField, ToolbarField;
            public MethodBase BagRead, ToolbarRead;
            public Type StackType;
            public ConstructorInfo StackCtor, EmptyCtor;
            public MethodInfo BagSlots, BagWrite, ToolbarWrite;

            public string Describe() =>
                $"bag {BagField.DeclaringType?.Name}.{BagField.Name} ({BagField.FieldType.Name}, read {BagRead.Name}, write {BagWrite.Name}), " +
                $"toolbar {ToolbarField.DeclaringType?.Name}.{ToolbarField.Name} ({ToolbarField.FieldType.Name}, read {ToolbarRead.Name}, write {ToolbarWrite.Name}), " +
                $"stack {StackType.Name}";
        }

        const BindingFlags Inst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

        /// <summary>Throws with a readable reason when any step is missing or ambiguous.</summary>
        public static Access Resolve(Type wrapper, Type itemStack)
        {
            var listType = typeof(List<>).MakeGenericType(itemStack);
            var bagGetter = wrapper.GetProperty("Bag", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod()
                ?? throw new Exception("Bag getter not found");
            var toolbarGetter = wrapper.GetProperty("Toolbar", BindingFlags.Public | BindingFlags.Instance)?.GetGetMethod()
                ?? throw new Exception("Toolbar getter not found");

            var (bagPlayer, bagField, bagRead) = FieldChain(bagGetter, listType);
            var (toolbarPlayer, toolbarField, toolbarRead) = FieldChain(toolbarGetter, listType);
            if (bagPlayer != toolbarPlayer) throw new Exception("Bag and Toolbar read different player fields");
            if (bagField == toolbarField) throw new Exception("Bag and Toolbar read the same field");

            var stackType = StackTypeOf(bagField.FieldType, itemStack);
            if (StackTypeOf(toolbarField.FieldType, itemStack) != stackType) throw new Exception("bag and toolbar use different stack types");
            var arrayType = stackType.MakeArrayType();
            var ctor = stackType.GetConstructor(Inst, null, new[] { itemStack }, null) ?? throw new Exception($"{stackType.Name}(item stack) not found");
            var empty = stackType.GetConstructor(Inst, null, Type.EmptyTypes, null) ?? throw new Exception($"{stackType.Name}() not found");

            return new Access
            {
                PlayerField = bagPlayer, BagField = bagField, ToolbarField = toolbarField, BagRead = bagRead, ToolbarRead = toolbarRead,
                StackType = stackType, StackCtor = ctor, EmptyCtor = empty,
                BagWrite = Single(bagField.FieldType, m => m.ReturnType == typeof(void) && Params(m, arrayType, typeof(bool)), "bag write (S[], bool)"),
                BagSlots = Single(bagField.FieldType, m => m.ReturnType == arrayType && m.GetParameters().Length == 0, "bag slots S[] ()"),
                ToolbarWrite = Single(toolbarField.FieldType, m => m.ReturnType == typeof(void) && Params(m, arrayType), "toolbar write (S[])"),
            };
        }

        /// <summary>
        /// Slot for each stack: its own when in range and not yet taken (earlier stacks win), else the next free one in
        /// list order. Null when they don't all fit.
        /// </summary>
        public static int[] PlaceSlots(IList<int> wanted, int size)
        {
            var taken = new bool[size];
            var result = new int[wanted.Count];
            var rest = new List<int>();
            for (int i = 0; i < wanted.Count; i++)
            {
                var w = wanted[i];
                if (w >= 0 && w < size && !taken[w]) { taken[w] = true; result[i] = w; }
                else rest.Add(i);
            }
            foreach (var i in rest)
            {
                var free = Array.IndexOf(taken, false);
                if (free < 0) return null;
                taken[free] = true;
                result[i] = free;
            }
            return result;
        }

        static bool Params(MethodInfo m, params Type[] types) =>
            m.GetParameters().Select(x => x.ParameterType).SequenceEqual(types);

        static MethodInfo Single(Type t, Func<MethodInfo, bool> match, string what)
        {
            // a virtual method overridden in a subclass appears once per declaring type: one per base definition
            var all = t.GetMethods(Inst).Where(m => !m.IsAbstract && match(m))
                .GroupBy(m => m.GetBaseDefinition()).Select(g => g.First()).ToList();
            if (all.Count != 1) throw new Exception($"{t.Name}: {all.Count} candidates for {what}");
            return all[0];
        }

        /// <summary>The element type of the slot arrays an inventory type takes: a class with a constructor (item stack).</summary>
        static Type StackTypeOf(Type inventoryType, Type itemStack)
        {
            var types = inventoryType.GetMethods(Inst)
                .SelectMany(m => m.GetParameters().Select(x => x.ParameterType))
                .Where(x => x.IsArray && x.GetElementType().IsClass && x.GetElementType().GetConstructor(Inst, null, new[] { itemStack }, null) != null)
                .Select(x => x.GetElementType()).Distinct().ToList();
            if (types.Count != 1) throw new Exception($"{inventoryType.Name}: {types.Count} stack type candidates");
            return types[0];
        }

        /// <summary>From a getter's IL: the two fields it loads and the method it calls last (must return <paramref name="listType"/>).</summary>
        public static (FieldInfo playerField, FieldInfo inventoryField, MethodBase read) FieldChain(MethodInfo getter, Type listType)
        {
            var il = getter.GetMethodBody()?.GetILAsByteArray() ?? throw new Exception($"{getter.Name}: no IL");
            var module = getter.Module;
            var fields = new List<FieldInfo>();
            MethodBase lastCall = null;
            foreach (var (op, token) in WalkIl(il))
            {
                if (op == OpCodes.Ldfld) fields.Add(module.ResolveField(token));
                else if (op == OpCodes.Call || op == OpCodes.Callvirt) lastCall = module.ResolveMethod(token);
            }
            if (fields.Count != 2) throw new Exception($"{getter.Name}: expected 2 field loads, found {fields.Count}");
            if (!(lastCall is MethodInfo mi) || mi.ReturnType != listType) throw new Exception($"{getter.Name}: no {listType.Name} read method");
            return (fields[0], fields[1], lastCall);
        }

        static Dictionary<short, OpCode> opcodes;

        /// <summary>Each instruction with its 4-byte metadata token (0 for other operands, which are skipped by size).</summary>
        public static IEnumerable<(OpCode op, int token)> WalkIl(byte[] il)
        {
            if (opcodes == null)
                opcodes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
                    .Select(f => (OpCode)f.GetValue(null)).GroupBy(o => o.Value).ToDictionary(g => g.Key, g => g.First());
            int i = 0;
            while (i < il.Length)
            {
                short code = il[i++];
                if (code == 0xFE) code = unchecked((short)(0xFE00 | il[i++]));
                if (!opcodes.TryGetValue(code, out var op)) throw new Exception($"unknown IL opcode 0x{code:X}");
                int token = 0;
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget:
                    case OperandType.ShortInlineI:
                    case OperandType.ShortInlineVar: i += 1; break;
                    case OperandType.InlineVar: i += 2; break;
                    case OperandType.InlineI8:
                    case OperandType.InlineR: i += 8; break;
                    case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                    case OperandType.InlineField:
                    case OperandType.InlineMethod:
                    case OperandType.InlineTok:
                    case OperandType.InlineType: token = BitConverter.ToInt32(il, i); i += 4; break;
                    default: i += 4; break; // InlineBrTarget, InlineI, InlineSig, InlineString, ShortInlineR
                }
                yield return (op, token);
            }
        }
    }

    /// <summary>Files in a save folder.</summary>
    public static class SaveGameFiles
    {
        /// <summary>Printable ASCII runs of at least <paramref name="min"/> characters (scenario name in a save's game.dat).</summary>
        public static List<string> PrintableStrings(byte[] data, int min)
        {
            var result = new List<string>();
            var sb = new System.Text.StringBuilder();
            foreach (var b in data)
            {
                if (b >= 32 && b < 127) { sb.Append((char)b); continue; }
                if (sb.Length >= min) result.Add(sb.ToString());
                sb.Clear();
            }
            if (sb.Length >= min) result.Add(sb.ToString());
            return result;
        }

        /// <summary>
        /// Folders that may hold the scenario named in game.dat, in the order to try: Content/Scenarios/&lt;name&gt; for every
        /// string, and for numeric ones (Steam Workshop ids) steamapps/workshop/content/383120/&lt;id&gt;, steamapps being two
        /// levels above the game folder (…/steamapps/common/&lt;game&gt;/Content).
        /// </summary>
        public static List<string> ScenarioCandidates(byte[] gameDat, string contentDir)
        {
            var result = new List<string>();
            var gameRoot = System.IO.Path.GetDirectoryName(contentDir.TrimEnd('/', '\\'));
            var common = string.IsNullOrEmpty(gameRoot) ? null : System.IO.Path.GetDirectoryName(gameRoot);
            var steamapps = string.IsNullOrEmpty(common) ? null : System.IO.Path.GetDirectoryName(common);
            foreach (var name in PrintableStrings(gameDat, 3))
            {
                if (name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 || name.Trim() != name) continue;
                result.Add(System.IO.Path.Combine(contentDir, "Scenarios", name));
                if (!string.IsNullOrEmpty(steamapps) && name.All(char.IsDigit))
                    result.Add(System.IO.Path.Combine(steamapps, "workshop", "content", "383120", name));
            }
            return result;
        }
    }
}
