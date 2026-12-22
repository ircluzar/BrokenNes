// x64 megasprint, lane L3: the runner of I386.X64SelfTest (see x64rt.csproj).
using System.Reflection;

string? dll = null; var rest = new List<string>();
for (int i = 0; i < args.Length; i++) { if (args[i] == "-" && i + 1 < args.Length) dll = args[++i]; else rest.Add(args[i]); }
Assembly asm = typeof(NesEmulator.X86.I386).Assembly;
if (dll != null)
{
    string full = Path.GetFullPath(dll), dir = Path.GetDirectoryName(full)!;
    AppDomain.CurrentDomain.AssemblyResolve += (_, e) => { string p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll"); return File.Exists(p) ? Assembly.LoadFrom(p) : null; };
    asm = Assembly.LoadFrom(full);
    Console.WriteLine($"x64rt: the test inside {full}");
}
else Console.WriteLine("x64rt: the runtime compiled alone (shim)");
if (rest.Count > 0 && rest[0] == "fpu") return X64Rt.Recipes.FpuRecipeTests.Run(rest, dll != null ? asm : null);   // lane R-FPU: the x87 recipes (recipes/FpuRecipes.cs)
Type? t = asm.GetType("NesEmulator.X86.I386");
MethodInfo? m = t?.GetMethod("X64SelfTest", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
if (m == null) { Console.Error.WriteLine("x64rt: I386.X64SelfTest not found in " + asm.FullName); return 99; }
return (int)m.Invoke(null, new object[] { rest.ToArray() })!;
