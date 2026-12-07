using System.Runtime.CompilerServices;

// The residential tariff split is a pure function that the tests pin against the official
// worked example. Exposing internals to the test assembly keeps it out of the public API.
[assembly: InternalsVisibleTo("EnergyMonitor.Tests")]
