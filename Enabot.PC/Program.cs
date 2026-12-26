using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace Enabot.PC;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        var libs = Path.Combine(AppContext.BaseDirectory, "libs");
        AssemblyLoadContext.Default.Resolving += (context, assembly) =>
        {
            if (assembly.Name != "Newtonsoft.Json")
                return null;
            var path = Path.Combine(libs, assembly.Name + ".dll");
            return File.Exists(path) ? context.LoadFromAssemblyPath(path) : null;
        };
        Run();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new Form1());
    }
}
