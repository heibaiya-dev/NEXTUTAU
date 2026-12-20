using System;
using System.IO;
using Xunit;

namespace OpenUtau.Core.Util {
    public class CrashReportTest : IDisposable {
        readonly DirectoryInfo temp = Directory.CreateTempSubdirectory("nextutau-reports-");
        public void Dispose() => temp.Delete(recursive: true);

        [Theory]
        [InlineData("Authorization: Bearer abc123")]
        [InlineData("{\"api_key\":\"abc123\"}")]
        [InlineData("invalid sk-abc123")]
        [InlineData("password=abc123")]
        [InlineData("https://example.test/?access_token=abc123")]
        [InlineData("Cookie: session=abc123")]
        public void DiagnosticsDoNotExportCredentialsOrExceptionData(string message) {
            var ex = new InvalidOperationException("Failed to render", new IOException(message));
            ex.Data["key"] = "abc123";
            var report = CrashReport.CreateText(ex, "test", message);
            Assert.Contains("Failed to render", report);
            Assert.Contains(nameof(IOException), report);
            Assert.Contains("[redacted]", report);
            Assert.DoesNotContain("abc123", report);
            Assert.DoesNotContain(temp.FullName, report);
            var path = CrashReport.WriteText(temp.FullName, report, "test", writeDump: false);
            Assert.Equal(report, File.ReadAllText(path));
            Assert.Null(CrashReport.TakePrevious(temp.FullName, temp.FullName));
        }

        [Fact]
        public void NativeAndOnnxEvidenceForTheSameCrashAreConsumedOnlyOnce() {
            string directory = temp.FullName;
            File.WriteAllText(Path.Combine(directory, "onnx-last-attempt.txt"), "runner=DirectML");
            var file = CrashReport.WriteText(directory, "native report", "test", writeDump: false, native: true);
            Assert.Equal("native report", CrashReport.TakePrevious(directory, directory));
            Assert.Null(CrashReport.TakePrevious(directory, directory));
            Assert.Equal("native report", File.ReadAllText(file));
            Assert.Single(temp.GetFiles());
        }

        [Fact]
        public void LeftoverOnnxAttemptDoesNotTriggerAgainOnRestart() {
            string directory = temp.FullName;
            File.WriteAllText(Path.Combine(directory, "onnx-last-attempt.txt"), "runner=DirectML");
            var report = CrashReport.TakePrevious(directory, directory);
            Assert.Contains("previous-onnx-session-create", report);
            Assert.Contains("runner=DirectML", report);
            Assert.Null(CrashReport.TakePrevious(directory, directory));
            Assert.Equal(report, File.ReadAllText(Assert.Single(temp.GetFiles()).FullName));
        }
    }
}
