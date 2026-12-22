using Microsoft.AspNetCore.Mvc.Testing;

namespace Wemogy.CQRS.Extensions.FastEndpoints.UnitTests.Endpoints;

/// <summary>
/// The endpoint tests share one test web app and run one after another.
/// <para>
/// FastEndpoints keeps its service resolver in a static field that every started app overwrites. With one
/// <see cref="WebApplicationFactory{TEntryPoint}"/> per test class, xUnit ran the classes in parallel, and a class
/// whose app had already been disposed left the resolver pointing at a disposed service provider, so another
/// class's <c>Factory.Create</c> failed with an <see cref="ObjectDisposedException"/>.
/// </para>
/// </summary>
[CollectionDefinition(Name)]
public class TestWebAppCollection : ICollectionFixture<WebApplicationFactory<Program>>
{
    public const string Name = "TestWebApp";
}
