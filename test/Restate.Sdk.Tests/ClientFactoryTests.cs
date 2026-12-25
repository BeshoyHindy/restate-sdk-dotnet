using Restate.Sdk.Testing;

namespace Restate.Sdk.Tests;

/// <summary>The clients of an application and of a library it uses, each with a factory of its own.</summary>
public class ClientFactoryTests
{
    [Fact]
    public void Create_FindsTheClientsOfEveryRegisteredAssembly()
    {
        ClientFactory.Register(static (_, type, _, _) => type == typeof(IAppClient) ? new AppClient() : null);
        ClientFactory.Register(static (_, type, _, _) => type == typeof(ILibraryClient) ? new LibraryClient() : null);
        var ctx = new MockContext();

        Assert.IsType<AppClient>(ClientFactory.Create<IAppClient>(ctx));
        Assert.IsType<LibraryClient>(ClientFactory.Create<ILibraryClient>(ctx));
    }

    [Fact]
    public void Create_FindsTheClientsWhenTheLibraryRegistersFirst()
    {
        ClientFactory.Register(
            static (_, type, _, _) => type == typeof(IEarlyLibraryClient) ? new LibraryClient() : null);
        ClientFactory.Register(static (_, type, _, _) => type == typeof(ILateAppClient) ? new AppClient() : null);
        var ctx = new MockContext();

        Assert.IsType<AppClient>(ClientFactory.Create<ILateAppClient>(ctx));
        Assert.IsType<LibraryClient>(ClientFactory.Create<IEarlyLibraryClient>(ctx));
    }

    [Fact]
    public void Create_WithoutAFactoryForTheClient_Throws()
    {
        var error = Assert.Throws<NotSupportedException>(() => ClientFactory.Create<IUnknownClient>(new MockContext()));

        Assert.Contains(nameof(IUnknownClient), error.Message, StringComparison.Ordinal);
    }

    private interface IAppClient;

    private interface ILibraryClient;

    private interface ILateAppClient;

    private interface IEarlyLibraryClient;

    private interface IUnknownClient;

    private sealed class AppClient : IAppClient, ILateAppClient;

    private sealed class LibraryClient : ILibraryClient, IEarlyLibraryClient;
}
