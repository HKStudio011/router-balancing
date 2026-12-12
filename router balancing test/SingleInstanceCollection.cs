namespace router_balancing_test;

/// <summary>
/// Tests using process-global state (named mutex, Console.Error) must not overlap any
/// other collection, otherwise one test can observe another test's global side effects.
/// </summary>
[CollectionDefinition("SingleInstance", DisableParallelization = true)]
public sealed class SingleInstanceCollection;
