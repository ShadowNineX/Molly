using System.Reflection;
using System.Runtime.InteropServices;

namespace Molly.Runtime.Tests;

public sealed class RuntimeExportsTests
{
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate int LuaCall(nint state);

    private static LuaCall Export(string name) =>
        Marshal.GetDelegateForFunctionPointer<LuaCall>(typeof(RuntimeExports).GetMethod(name)!.MethodHandle.GetFunctionPointer());

    [Fact]
    public void ExposesOnlyTheThreeLuaLifecycleCalls()
    {
        var entries = typeof(RuntimeExports).GetMethods(BindingFlags.Public | BindingFlags.Static)
            .Select(method => method.GetCustomAttribute<UnmanagedCallersOnlyAttribute>())
            .OfType<UnmanagedCallersOnlyAttribute>()
            .Select(attribute => attribute.EntryPoint)
            .Order(StringComparer.Ordinal);
        Assert.Equal(["luaopen_molly", "molly_publish_lobby", "molly_shutdown"], entries);
    }

    [Fact]
    public void InitializingOutsideDrgReturnsNoLuaValuesAndDoesNotRequireSteam()
    {
        var open = Export(nameof(RuntimeExports.Open));
        Assert.Equal(0, open(0));
        Assert.Equal(0, open(1));
        Assert.Equal(0, open(1));
    }

    [Fact]
    public void ShutdownIsIdempotentAndLatePublicationCannotAttachToSteam()
    {
        var publish = Export(nameof(RuntimeExports.PublishLobby));
        var shutdown = Export(nameof(RuntimeExports.Shutdown));
        Assert.Equal(0, publish(0));
        Assert.Equal(0, publish(1));
        Assert.Equal(0, shutdown(0));
        Assert.Equal(0, shutdown(1));
        Assert.Equal(0, shutdown(1));
        Assert.Equal(0, publish(1));
    }
}
