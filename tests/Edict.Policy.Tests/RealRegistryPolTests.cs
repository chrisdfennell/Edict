using Edict.Policy;

namespace Edict.Policy.Tests;

/// <summary>
/// Exercises the codec against registry.pol files written by Windows itself, found
/// on whatever machine the tests run on. Nothing is committed to the repository:
/// these are real policy files belonging to a real domain, and a certificate blob
/// from someone's SYSVOL has no business in source control.
///
/// The load-bearing assertion is the byte-for-byte round trip. If we can read a
/// file Microsoft wrote and reproduce it exactly, the format is understood. If we
/// cannot, nothing built on top of it can be trusted — which is precisely the
/// failure this project is meant to design out.
/// </summary>
public sealed class RealRegistryPolTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private static IReadOnlyList<string> FindPolFiles()
    {
        var roots = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "GroupPolicy"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "GroupPolicyUsers"),
        };

        var found = new List<string>();

        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                found.AddRange(Directory.EnumerateFiles(root, "*.pol", SearchOption.AllDirectories));
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                // Some of the policy tree is not readable without elevation.
            }
        }

        return found;
    }

    [SkippableFact]
    public void Reads_every_registry_pol_on_this_machine()
    {
        var files = FindPolFiles();
        Skip.If(files.Count == 0, "No registry.pol files on this machine.");

        foreach (var file in files)
        {
            var entries = RegistryPolFile.ReadFile(file);

            output.WriteLine($"{file}");
            output.WriteLine($"    {entries.Count} entr(ies), {new FileInfo(file).Length} bytes");

            foreach (var entry in entries.Take(4))
            {
                output.WriteLine(
                    $"      {entry.Key}\\{entry.ValueName} = {entry.Type} {entry.DescribeValue()}");
            }
        }
    }

    [SkippableFact]
    public void Rewrites_a_windows_authored_file_byte_for_byte()
    {
        var files = FindPolFiles();
        Skip.If(files.Count == 0, "No registry.pol files on this machine.");

        foreach (var file in files)
        {
            var original = File.ReadAllBytes(file);
            var rewritten = RegistryPolFile.Write(RegistryPolFile.Read(original));

            Assert.True(
                original.AsSpan().SequenceEqual(rewritten),
                $"Round trip of '{file}' did not reproduce the original bytes " +
                $"({original.Length} in, {rewritten.Length} out). " +
                $"First difference at offset {FirstDifference(original, rewritten)}.");

            output.WriteLine($"{Path.GetFileName(file)}: {original.Length} bytes reproduced exactly");
        }
    }

    private static int FirstDifference(byte[] a, byte[] b)
    {
        var length = Math.Min(a.Length, b.Length);

        for (var i = 0; i < length; i++)
        {
            if (a[i] != b[i])
            {
                return i;
            }
        }

        return length;
    }
}
