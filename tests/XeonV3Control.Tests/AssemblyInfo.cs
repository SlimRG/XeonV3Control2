using Microsoft.VisualStudio.TestTools.UnitTesting;

// Test methods run in parallel; each test uses its own temporary directories.
[assembly: Parallelize(Workers = 0, Scope = ExecutionScope.MethodLevel)]
