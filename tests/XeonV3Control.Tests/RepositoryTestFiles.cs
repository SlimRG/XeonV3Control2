namespace XeonV3Control.Tests;

internal static class RepositoryTestFiles
{
    internal static string Find(params string[] relativePath)
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, Path.Combine(relativePath));
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        // After source reorganization, callers may still reference the old flat paths.
        // Resolve by file name so tests do not depend on the exact intermediate directories.
        string fileName = relativePath.Length == 0 ? string.Empty : relativePath[^1];
        if (fileName.Length != 0)
        {
            for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                string root = directory.FullName;
                foreach (string candidate in Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories))
                {
                    if (candidate.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar) ||
                        candidate.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar))
                    {
                        continue;
                    }
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException(string.Join(Path.DirectorySeparatorChar, relativePath));
    }
}
