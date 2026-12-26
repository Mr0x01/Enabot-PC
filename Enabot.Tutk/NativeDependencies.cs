namespace Enabot.Tutk;

internal static class NativeDependencies
{
    internal static string DirectoryPath => Path.Combine(AppContext.BaseDirectory, "libs");

    internal static nint Load(string path) =>
        System.Runtime.InteropServices.NativeLibrary.Load(Path.GetFullPath(path),
            typeof(NativeDependencies).Assembly,
            System.Runtime.InteropServices.DllImportSearchPath.UseDllDirectoryForDependencies |
            System.Runtime.InteropServices.DllImportSearchPath.System32);
}
