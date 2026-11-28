// Offline check of a game build, by reflection only (nothing of the game runs):
//   dotnet run --project tools/check-game-build -- <Managed folder> [<Assembly-CSharp.dll>]
// The Managed folder supplies the dependencies (ModApi.dll, Mif.dll, UnityEngine…); the second argument picks another
// Assembly-CSharp.dll, e.g. a playfield server's next to the client's Managed folder.
// 1. GameInternals shapes (signals, main power, shield, device lists): the same rules as GameInternals.cs, applied to every
//    concrete game object class. A build is fine when every structure class has exactly one candidate and nothing is ambiguous.
// 2. Single-player inventory access (GameInventory.Resolve on the API's PlayerBridge).
// 3. Single-player player info (the game's own PlayerInfo ()). 4. Single-player PDA chapter state (GamePda.Resolve).
// Prints the SHA-256 for KnownGameBuilds. Exit code 1 when a check fails.
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;

if (args.Length < 1) { Console.Error.WriteLine("usage: check-game-build <Managed folder> [<Assembly-CSharp.dll>]"); return 2; }
var dir = args[0];
var gameDll = args.Length > 1 ? args[1] : Path.Combine(dir, "Assembly-CSharp.dll");
var alc = new AssemblyLoadContext("game");
alc.Resolving += (ctx, name) => { var p = Path.Combine(dir, name.Name + ".dll"); return File.Exists(p) ? ctx.LoadFromAssemblyPath(p) : null; };
var game = alc.LoadFromAssemblyPath(Path.GetFullPath(gameDll));
var modapi = alc.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(dir, "ModApi.dll")));
var mif = alc.LoadFromAssemblyPath(Path.GetFullPath(Path.Combine(dir, "Mif.dll")));
Console.WriteLine($"{gameDll}\nSHA-256 {Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(gameDll))).ToLowerInvariant()}\n");
var failed = false;

const BindingFlags Inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
IEnumerable<FieldInfo> AllFields(Type t) { for (; t != null && t != typeof(object); t = t.BaseType) foreach (var f in t.GetFields(Inst | BindingFlags.DeclaredOnly)) yield return f; }
IEnumerable<MethodInfo> AllMethods(Type t) { for (; t != null && t != typeof(object); t = t.BaseType) foreach (var m in t.GetMethods(Inst | BindingFlags.DeclaredOnly)) yield return m; }

// ----- 1. GameInternals shapes
Type[] types;
try { types = game.GetTypes(); } catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray(); }
var devList = modapi.GetType("Eleon.Modding.IDevicePosList");
var gameObjectBase = game.GetType("Eleon.ModBridge.EntityBridge")?.GetProperty("Entity")?.PropertyType;
if (gameObjectBase == null) { Console.WriteLine("FAIL: EntityBridge.Entity not found"); return 1; }
var concrete = types.Where(t => t.IsClass && !t.IsAbstract && gameObjectBase.IsAssignableFrom(t)).ToList();
int structures = 0, ok = 0;
var deviceListCounts = new HashSet<int>();
foreach (var t in concrete)
{
    var found = new List<(FieldInfo f, MethodInfo m)>();
    foreach (var f in AllFields(t))
    {
        try
        {
            found.AddRange(AllMethods(f.FieldType).Where(m =>
            {
                var ps = m.GetParameters();
                return m.ReturnType == typeof(void) && ps.Length == 4 && ps[0].ParameterType == typeof(string) && ps[1].ParameterType == typeof(bool) && ps[3].ParameterType.IsAssignableFrom(t);
            }).Select(m => (f, m)));
        }
        catch { }
    }
    if (found.Count == 0) continue;
    structures++;
    if (found.Count != 1) { Console.WriteLine($"FAIL {t.Name}: {found.Count} signal method candidates"); failed = true; continue; }
    var logic = found[0].f.FieldType;
    var pane = found[0].m.GetParameters()[2].ParameterType;
    var data = AllFields(logic).FirstOrDefault(f => f.FieldType.GetNestedType("EnumShieldState", Inst) != null);
    if (data == null) { Console.WriteLine($"FAIL {t.Name}: structure data (EnumShieldState) not found"); failed = true; continue; }
    var dt = data.FieldType;
    var shieldEnum = dt.GetNestedType("EnumShieldState", Inst);
    var states = AllFields(dt).Count(f => f.FieldType == shieldEnum);
    var caps = AllMethods(dt).Count(m => { var ps = m.GetParameters(); return m.ReturnType == typeof(int) && ps.Length == 3 && ps.All(p => p.IsOut && p.ParameterType == typeof(int).MakeByRefType()); });
    var lists = AllFields(dt).Count(f => devList.IsAssignableFrom(f.FieldType));
    deviceListCounts.Add(lists);
    var players = concrete.Where(c => AllFields(c).Any(f => f.FieldType == pane)).ToList();
    var power = players.Select(p => AllMethods(p).Count(x =>
    {
        var ps = x.GetParameters();
        return x.ReturnType == typeof(bool) && ps.Length == 3 && ps[0].ParameterType == typeof(bool) && ps[1].ParameterType.IsAssignableFrom(logic) && ps[2].ParameterType == typeof(bool);
    })).ToList();
    var withPower = power.Where(n => n > 0).ToList(); // only the player classes have the switch
    var good = states >= 1 && caps == 1 && lists > 0 && withPower.Count > 0 && withPower.All(n => n == 1);
    if (good) ok++;
    else { Console.WriteLine($"FAIL {t.Name}: shield state fields {states}, capacity methods {caps}, device lists {lists}, power methods per player class [{string.Join(",", withPower)}]"); failed = true; }
}
Console.WriteLine($"GameInternals: {ok} of {structures} structure classes fine, device lists per structure: {string.Join("/", deviceListCounts)} (build 5232: 12 of 12, 49)");
if (structures == 0) { Console.WriteLine("FAIL: no structure class with a signal method"); failed = true; }

// ----- 2. single-player inventory access
var wrapper = game.GetType("Eleon.ModBridge.PlayerBridge");
var itemStack = mif.GetType("Eleon.Modding.ItemStack");
try { Console.WriteLine("SP inventory: " + VoxtaBridge.GameInventory.Resolve(wrapper, itemStack).Describe()); }
catch (Exception e) { Console.WriteLine("FAIL SP inventory: " + e.Message); failed = true; }

// ----- 3. single-player player info: the game's own PlayerInfo () on the player classes (client builds only)
var playerInfoType = mif.GetType("Eleon.Modding.PlayerInfo");
var infoMethods = concrete.Select(t => (t, n: AllMethods(t).Where(m => m.ReturnType == playerInfoType && m.GetParameters().Length == 0)
    .Select(m => m.GetBaseDefinition()).Distinct().Count())).Where(x => x.n > 0).ToList();
Console.WriteLine("SP player info: " + (infoMethods.Count == 0 ? "no PlayerInfo () method (expected on server builds; SP then builds it from ModApi v2)"
    : string.Join(", ", infoMethods.Select(x => $"{x.t.Name} {x.n}{(x.n == 1 ? "" : " AMBIGUOUS")}"))));

// ----- 4. single-player PDA chapters (client builds; the PF server has the same PDA code)
var pdaBridge = game.GetType("Eleon.ModBridge.PdaBridge");
var chapterState = game.GetType("Eleon.Pda.ChapterState");
var chapterData = modapi.GetType("Eleon.Pda.ChapterData");
try
{
    var pda = VoxtaBridge.GamePda.Resolve(pdaBridge, chapterState, chapterData);
    Console.WriteLine("SP PDA: " + pda.Describe());
    // the state is read from the local player: the class with the PlayerInfo () method (client builds)
    foreach (var (t, _) in infoMethods)
    {
        var n = VoxtaBridge.GamePda.ManagerFields(t, pda).Count;
        Console.WriteLine($"SP PDA on player class {t.Name}: {n} manager field(s){(n == 1 ? "" : " FAIL")}");
        if (n != 1) failed = true;
    }
}
catch (Exception e) { Console.WriteLine("FAIL SP PDA: " + e.Message); failed = true; }

Console.WriteLine(failed ? "\nRESULT: FAIL" : "\nRESULT: ok (an in-game test still decides)");
return failed ? 1 : 0;
