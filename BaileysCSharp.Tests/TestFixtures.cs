namespace BaileysCSharp.Tests
{
    /// <summary>
    /// Copies a read-only fixture set from the output's TestData folder into a fresh, unique temp directory,
    /// so tests may freely mutate it (FileKeyStore renames and writes files). Dispose deletes the copy.
    /// </summary>
    public sealed class TestFixtures : IDisposable
    {
        public string Root { get; }

        private TestFixtures(string root) { Root = root; }

        public static string DataRoot => Path.Combine(AppContext.BaseDirectory, "TestData");

        /// <summary>Empty unique temp directory.</summary>
        public static TestFixtures Empty()
        {
            var dir = Path.Combine(Path.GetTempPath(), "BaileysCSharp.Tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return new TestFixtures(dir);
        }

        /// <summary>Unique temp directory populated with a copy of TestData/&lt;relativePath&gt;.</summary>
        public static TestFixtures Copy(string relativePath)
        {
            var source = Path.Combine(DataRoot, relativePath);
            if (!Directory.Exists(source))
                throw new DirectoryNotFoundException($"Fixture set not found: {source}");
            var fixtures = Empty();
            CopyDirectory(source, fixtures.Root);
            return fixtures;
        }

        public string PathTo(params string[] parts) => Path.Combine([Root, .. parts]);

        private static void CopyDirectory(string source, string target)
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source))
                File.Copy(file, Path.Combine(target, Path.GetFileName(file)));
            foreach (var dir in Directory.GetDirectories(source))
                CopyDirectory(dir, Path.Combine(target, Path.GetFileName(dir)));
        }

        public void Dispose()
        {
            try { if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true); }
            catch (IOException) { /* best effort: temp dir */ }
            catch (UnauthorizedAccessException) { }
        }
    }
}
