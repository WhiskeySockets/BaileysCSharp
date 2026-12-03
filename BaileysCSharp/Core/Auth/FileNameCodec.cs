using System.Text;

namespace BaileysCSharp.Core.Auth
{
    /// <summary>File naming for the Baileys <c>useMultiFileAuthState</c> layout.</summary>
    public static class FileNameCodec
    {
        /// <summary>Baileys <c>fixFileName</c>: <c>/</c> becomes <c>__</c>, <c>:</c> becomes <c>-</c>.</summary>
        public static string FixFileName(string name) => name.Replace("/", "__").Replace(":", "-");

        /// <summary><c>{type}-{id}.json</c> after <see cref="FixFileName"/> plus escaping of characters invalid in Windows file names.</summary>
        public static string KeyFileName(SignalKeyType type, string id)
            => EscapeInvalid(FixFileName($"{type.Name}-{id}.json"));

        /// <summary>Escapes characters that are invalid in Windows file names (and control characters) as <c>%XX</c>.</summary>
        public static string EscapeInvalid(string name)
        {
            StringBuilder? sb = null;
            for (var i = 0; i < name.Length; i++)
            {
                var c = name[i];
                if (c < 0x20 || c == '<' || c == '>' || c == '"' || c == '|' || c == '?' || c == '*' || c == '\\' || c == 0x7f)
                {
                    sb ??= new StringBuilder(name, 0, i, name.Length + 8);
                    sb.Append('%').Append(((int)c).ToString("X2"));
                }
                else sb?.Append(c);
            }
            return sb?.ToString() ?? name;
        }

        /// <summary>
        /// Combines folder and file name and verifies the result stays directly inside the folder
        /// (ids come from the network and must not traverse).
        /// </summary>
        public static string SafeCombine(string folder, string fileName)
        {
            var root = Path.GetFullPath(folder);
            var full = Path.GetFullPath(Path.Combine(root, fileName));
            var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            if (!full.StartsWith(rootWithSep, StringComparison.Ordinal)
                || !string.Equals(Path.GetDirectoryName(full)?.TrimEnd(Path.DirectorySeparatorChar), root.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
                throw new InvalidOperationException($"File name '{fileName}' resolves outside the auth folder.");
            return full;
        }
    }

    internal static class AtomicFile
    {
        /// <summary>Writes to a temp file and renames over the target. Retries the rename, then falls back to a direct write.</summary>
        public static async Task WriteAllBytesAsync(string path, byte[] content, CancellationToken ct)
        {
            var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllBytesAsync(tmp, content, ct).ConfigureAwait(false);
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        File.Move(tmp, path, overwrite: true);
                        return;
                    }
                    catch (IOException) when (attempt < 2)
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // Rename keeps failing (AV scanner / network share): fall back to a direct write.
                        await File.WriteAllBytesAsync(path, content, ct).ConfigureAwait(false);
                        return;
                    }
                }
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch (IOException) { }
            }
        }
    }
}
