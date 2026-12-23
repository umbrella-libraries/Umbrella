namespace Umbrella.CodingStandards.Tools.PackageAudit;

/// <summary>
/// Walks the folders that hold a repository's own source.
/// </summary>
internal static class RepositoryFolders
{
	private static readonly IReadOnlyCollection<string> _ignoredDirectories = ["node_modules", "bin", "obj", "artifacts"];

	private static readonly EnumerationOptions _enumerationOptions = new() { AttributesToSkip = 0, IgnoreInaccessible = true };

	/// <summary>
	/// Returns the root and every folder below it, except hidden folders, build output, installed packages, nested
	/// repositories and worktrees, folders that can't be read, and links, which can loop.
	/// </summary>
	public static IEnumerable<string> Enumerate(string rootDirectory)
	{
		Stack<string> pending = new([rootDirectory]);

		while (pending.TryPop(out string? directory))
		{
			yield return directory;

			foreach (DirectoryInfo child in new DirectoryInfo(directory).EnumerateDirectories("*", _enumerationOptions))
			{
				if (!child.Name.StartsWith(".", StringComparison.Ordinal)
					&& !_ignoredDirectories.Contains(child.Name, StringComparer.OrdinalIgnoreCase)
					&& child.LinkTarget is null
					&& !Path.Exists(Path.Combine(child.FullName, ".git")))
				{
					pending.Push(child.FullName);
				}
			}
		}
	}

	public static IEnumerable<string> EnumerateFiles(string directory)
		=> Directory.EnumerateFiles(directory, "*", _enumerationOptions);
}
