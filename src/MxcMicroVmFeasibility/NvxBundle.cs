using System.Security.Cryptography;
using System.Text.Json;

namespace MxcMicroVmFeasibility;

/// <summary>Re-checks the staged NVX bundle, because MXC trusts it unchanged at runtime.</summary>
internal static class NvxBundle
{
    internal const string DirectoryName = "aci-edge-sandboxes";

    // Pinned from SOURCE-MANIFEST.json in Microsoft.Mxc.Sdk.Nvx.Runtime 1.1.0.
    internal static readonly IReadOnlyDictionary<string, string> Pins = new Dictionary<string, string>
    {
        ["bin/openvmm.exe"] = "05869020fee476b877d37519356929fc9e9b9cc473ea12bb3c9428250440f66f",
        ["bin/aci_edge_agent.dll"] = "eba0d57782e0cdb172d2f2ead0ff164fbc3e0e39d00e7223c4c9b77717f1c99a",
        ["bin/direct-images.exe"] = "03dfa4d44083e071e73d145724a742a023843377fe2b7da8a72a7549a091b6a3",
        ["guest/vmlinux"] = "2328113dd245f0e22dd7d753da5031263f837bbaf3d46fdf03d8a51c03ed5c31",
        ["guest/initramfs-edge.cpio.gz"] = "887873549239318d504e112994e15c1f0d1a407bf05208dd3c0a142b59b3a1e1"
    };

    internal static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, DirectoryName);

    internal static BundleVerification Verify(string directory)
    {
        var problems = new List<string>();
        string sums = Path.Combine(directory, "SHA256SUMS");
        if (!File.Exists(sums))
        {
            return new(false, 0, null, null, ["SHA256SUMS is missing."]);
        }

        var listed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string line in File.ReadAllLines(sums))
        {
            if (line.Length == 0) continue;
            string[] parts = line.Split("  ", 2);
            if (parts.Length != 2 || parts[0].Length != 64 || !listed.TryAdd(parts[1], parts[0]))
            {
                problems.Add($"Malformed SHA256SUMS line: {line}");
                continue;
            }
            string full = Path.GetFullPath(Path.Combine(directory, parts[1]));
            if (!full.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"Listed path escapes the bundle: {parts[1]}");
            }
            else if (!File.Exists(full))
            {
                problems.Add($"Missing: {parts[1]}");
            }
            else if (!string.Equals(Hash(full), parts[0], StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"Hash mismatch: {parts[1]}");
            }
        }

        foreach (var (path, pin) in Pins)
        {
            if (!listed.TryGetValue(path, out string? actual) || !string.Equals(actual, pin, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"Pin mismatch: {path}");
            }
        }

        string? abi = null;
        string manifest = Path.Combine(directory, "SOURCE-MANIFEST.json");
        if (File.Exists(manifest))
        {
            using var json = JsonDocument.Parse(File.ReadAllText(manifest));
            abi = json.RootElement.GetProperty("edge").GetProperty("runtime_abi").GetString();
        }
        if (abi != "microvm-abi-v2-edge-ramfs-v7") problems.Add($"Unexpected runtime ABI: {abi ?? "missing"}");

        string bundleManifest = Path.Combine(directory, "bundle-manifest.json");
        string? manifestHash = File.Exists(bundleManifest) ? Hash(bundleManifest) : null;
        if (manifestHash is null) problems.Add("bundle-manifest.json is missing.");

        return new(problems.Count == 0, listed.Count, manifestHash, abi, problems);
    }

    internal static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }
}

internal sealed record BundleVerification(
    bool Verified, int FileCount, string? BundleManifestSha256, string? RuntimeAbi, IReadOnlyList<string> Problems);
