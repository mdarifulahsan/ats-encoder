using System.Runtime.CompilerServices;
using AtsEncoder.Core;

namespace AtsEncoder.Tests;

static class TestSetup
{
    /// <summary>Keeps test logs and settings out of the real %LOCALAPPDATA%\ATS Encoder.</summary>
    [ModuleInitializer]
    internal static void Init() => AppPaths.Root = Path.Combine(Path.GetTempPath(), "ats-encoder-tests");
}
