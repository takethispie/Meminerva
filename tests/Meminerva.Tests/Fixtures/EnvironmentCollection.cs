namespace Meminerva.Tests.Fixtures;

/// <summary>
/// Tests that mutate process environment variables share this collection so xUnit runs them
/// sequentially instead of racing each other.
/// </summary>
[CollectionDefinition("environment")]
public class EnvironmentCollection
{
}
