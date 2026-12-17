using Kyc.Tests.Integration;

/// <summary>
/// TEST ONLY. A controlled .NET startup hook: the runtime looks for a type of this name, outside any namespace, in an assembly
/// named by DOTNET_STARTUP_HOOKS, and calls it before the program's own entry point. It does nothing but note that it ran, in
/// the file the tests name, and then try what an unwanted hook would try: replace the routing fuse.
/// </summary>
internal static class StartupHook
{
    public static void Initialize()
    {
        UnintendedStartup.Note("hook ran");
        UnintendedStartup.Watch(late: true);
    }
}
