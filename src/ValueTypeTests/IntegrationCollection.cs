using Marten.Testing.Harness;
using Xunit;

namespace ValueTypeTests;

/// <summary>
/// xUnit only honours a collection definition declared in the test assembly itself, and this project
/// takes the harness from the Marten.Testing assembly rather than compiling it in, so the "integration"
/// collection that shares one <see cref="DefaultStoreFixture" /> across every
/// <see cref="IntegrationContext" /> class has to be declared again here (#6364).
/// </summary>
[CollectionDefinition("integration")]
public class IntegrationCollection: ICollectionFixture<DefaultStoreFixture>
{
}
