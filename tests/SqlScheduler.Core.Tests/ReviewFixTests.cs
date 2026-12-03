using SqlScheduler.Core.Execution;
using Xunit;

namespace SqlScheduler.Core.Tests;

public class ReviewFixTests
{
    [Fact]
    public void A_virtual_environment_brings_its_base_python_into_the_check()
    {
        var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "sqlsched-venv-" + Guid.NewGuid().ToString("N")));
        try
        {
            var scripts = root.CreateSubdirectory("Scripts");
            var exe = Path.Combine(scripts.FullName, "python.exe");
            Assert.Empty(ProcessJobExecutor.PythonEnvironmentPaths(exe));
            File.WriteAllLines(Path.Combine(root.FullName, "pyvenv.cfg"), ["include-system-site-packages = false", @"home = C:\SomeBase\Python"]);
            var paths = ProcessJobExecutor.PythonEnvironmentPaths(exe);
            Assert.Contains(@"C:\SomeBase\Python", paths);
            Assert.Contains(Path.Combine(root.FullName, "Lib", "site-packages"), paths);
        }
        finally { root.Delete(true); }
    }
}
