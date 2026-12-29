using System.Diagnostics;
using System.Globalization;

// Started the way an efbundle is: --connection <value>. The value is "<folder>;<name>;<mode>".
// Writes <folder>/<name>.pid once it runs, then does what the mode says:
//   sleep        stays for ten minutes
//   tree         starts a child that sleeps, then sleeps
//   exit:<n>     exits with <n>
//   leave:<n>    starts a child that sleeps and exits with <n>, so the child keeps the inherited output open
//   fail-on-go   exits 1 as soon as <folder>/go exists
var value = args[Array.IndexOf(args, "--connection") + 1].Split(';');
var (folder, name, mode) = (value[0], value[1], value[2]);
var stay = TimeSpan.FromMinutes(10);

Console.WriteLine($"{name} is applying migrations");

if (mode == "tree" || mode.StartsWith("leave:", StringComparison.Ordinal))
{
    var child = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
    child.ArgumentList.Add("--connection");
    child.ArgumentList.Add($"{folder};{name}-child;sleep");
    Process.Start(child)!.Dispose();
}

// Moved into place, so that a reader never sees it half written.
var marker = Path.Combine(folder, name + ".pid");
File.WriteAllText(marker + ".tmp", Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
File.Move(marker + ".tmp", marker);

if (mode.Contains(':', StringComparison.Ordinal))
    return int.Parse(mode[(mode.IndexOf(':', StringComparison.Ordinal) + 1)..], CultureInfo.InvariantCulture);

if (mode == "fail-on-go")
{
    var since = Stopwatch.StartNew();
    while (!File.Exists(Path.Combine(folder, "go")) && since.Elapsed < stay) Thread.Sleep(20);
    Console.Error.WriteLine($"{name}: made-up failure");
    return 1;
}

Thread.Sleep(stay);
return 0;
