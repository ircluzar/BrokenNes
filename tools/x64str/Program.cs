// x64 megasprint, lane L5B: the runner of I386.X64StrTest (see x64str.csproj).
using System.Reflection;

string? dll = null; var rest = new List<string>();
for (int i = 0; i < args.Length; i++) { if (args[i] == "-" && i + 1 < args.Length) dll = args[++i]; else rest.Add(args[i]); }
if (dll == null) { Console.Error.WriteLine("usage: x64str - <BrokenNes.Workshop.dll> [seeds=N] [first=S] [kind=..] [rep=..] [a16=..] [verbose]"); return 99; }
void Default(string k, string v) { if (Environment.GetEnvironmentVariable(k) == null) Environment.SetEnvironmentVariable(k, v); }
Default("X86_BACKEND", "x64"); Default("X86_JITHOT", "2"); Default("X86_JITSYNC", "1"); Default("X86_X64STRCOUNT", "1");
string full = Path.GetFullPath(dll), dir = Path.GetDirectoryName(full)!;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) => { string p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll"); return File.Exists(p) ? Assembly.LoadFrom(p) : null; };
Assembly asm = Assembly.LoadFrom(full);
Console.WriteLine($"x64str: the test inside {full}; " + string.Join(" ", new[] { "X86_BACKEND", "X86_JITHOT", "X86_JITSYNC", "X86_X64STR", "X86_X64STRMUT", "X86_X64GUARD", "X86_X64DENY", "X86_X64COND" }.Where(k => Environment.GetEnvironmentVariable(k) != null).Select(k => k + "=" + Environment.GetEnvironmentVariable(k))));
MethodInfo? m = asm.GetType("NesEmulator.X86.I386")?.GetMethod("X64StrTest", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
if (m == null) { Console.Error.WriteLine("x64str: I386.X64StrTest not found in " + asm.FullName); return 99; }
return (int)m.Invoke(null, new object[] { rest.ToArray() })!;
