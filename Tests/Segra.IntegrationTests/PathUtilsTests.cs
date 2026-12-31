using Segra.Backend.Shared;
using Xunit;

namespace Segra.IntegrationTests
{
    public class PathUtilsTests
    {
        [Fact]
        public void GetUniqueFilePath_AvoidsExistingAndPartialCollisions()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"segra-unique-{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                string target = Path.Combine(tempDir, "2026-12-31_00-55-46.mp4");
                Assert.Equal(target.Replace('\\', '/'), PathUtils.GetUniqueFilePath(target));

                File.WriteAllText(target, "a");
                string first = Path.Combine(tempDir, "2026-12-31_00-55-46_1.mp4");
                Assert.Equal(first.Replace('\\', '/'), PathUtils.GetUniqueFilePath(target));

                File.WriteAllText(first + ".partial", "b");
                string second = Path.Combine(tempDir, "2026-12-31_00-55-46_2.mp4");
                Assert.Equal(second.Replace('\\', '/'), PathUtils.GetUniqueFilePath(target));
            }
            finally
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
