using BenchmarkDotNet.Running;

// dotnet run -c Release -- --filter *          (all)
// dotnet run -c Release -- --filter *Proxy*    (one group)
BenchmarkSwitcher.FromAssembly(typeof(Program).Assembly).Run(args);
