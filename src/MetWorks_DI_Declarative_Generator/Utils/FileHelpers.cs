using System;
using System.IO;

namespace MetWorks.DI.Declarative.Generator.Utils
{
    internal static class FileHelpers
    {
        // Writes newBytes to path only if different. Returns true if file was created/updated.
        public static bool WriteFileIfDifferent(string path, byte[] newBytes)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            ArgumentNullException.ThrowIfNull(newBytes);

            path = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(path)!;
            Directory.CreateDirectory(dir);
            var tmp = Path.Combine(dir, $".{Guid.NewGuid():N}.tmp");
            var ownsTempFile = false;

            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    ownsTempFile = true;
                    stream.Write(newBytes);
                }

                if (File.Exists(path) && FilesAreEqual(path, tmp))
                    return false;

                // A same-directory overwrite avoids File.Replace's intermediate backup on Windows.
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            finally
            {
                if (ownsTempFile)
                    File.Delete(tmp);
            }
        }

        private static bool FilesAreEqual(string a, string b)
        {
            const int bufferSize = 81920;
            using var fsA = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var fsB = File.OpenRead(b);
            if (fsA.Length != fsB.Length) return false;

            var bufferA = new byte[bufferSize];
            var bufferB = new byte[bufferSize];
            int readA;
            while ((readA = fsA.Read(bufferA, 0, bufferSize)) > 0)
            {
                var readB = fsB.ReadAtLeast(bufferB.AsSpan(0, readA), readA, throwOnEndOfStream: false);
                if (readA != readB || !bufferA.AsSpan(0, readA).SequenceEqual(bufferB.AsSpan(0, readB)))
                    return false;
            }
            return fsB.ReadByte() == -1;
        }
    }
}
