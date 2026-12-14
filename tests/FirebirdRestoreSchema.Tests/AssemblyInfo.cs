// Static Log state (writer + level) is shared by all tests, so test collections must never run in parallel.
[assembly: Xunit.v3.ParallelizationAttribute(Mode = Xunit.Sdk.ParallelMode.None)]
