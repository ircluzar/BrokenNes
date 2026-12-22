// x64 megasprint, lane L5 (Mem): the runner of I386.X64MemSelfTest (see x64memtest.csproj).
using System.Reflection;

if (args.Length == 0) { Console.Error.WriteLine("x64memtest <BrokenNes dll> [only=<name part>] [verbose]"); return 98; }
string full = Path.GetFullPath(args[0]), dir = Path.GetDirectoryName(full)!;
AppDomain.CurrentDomain.AssemblyResolve += (_, e) => { string p = Path.Combine(dir, new AssemblyName(e.Name).Name + ".dll"); return File.Exists(p) ? Assembly.LoadFrom(p) : null; };
Assembly asm = Assembly.LoadFrom(full);
Type? t = asm.GetType("NesEmulator.X86.I386");
MethodInfo? m = t?.GetMethod("X64MemSelfTest", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
if (m == null) { Console.Error.WriteLine("x64memtest: I386.X64MemSelfTest not found in " + asm.FullName); return 99; }
return (int)m.Invoke(null, new object[] { args.Skip(1).ToArray() })!;
