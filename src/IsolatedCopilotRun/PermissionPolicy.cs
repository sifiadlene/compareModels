namespace IsolatedCopilotRun;

/// <summary>Shared workspace path policy for the isolated executor.</summary>
public static class PermissionPolicy
{
    public const string Workspace = "/workspace";

    public static bool IsInsideWorkspace(string path)
    {
        if (!path.StartsWith('/') || path.Contains('\0') || path.Contains('\\'))
        {
            return false;
        }

        var segments = new List<string>();
        foreach (string segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    return false;
                }

                segments.RemoveAt(segments.Count - 1);
                continue;
            }

            segments.Add(segment);
        }

        return segments.Count > 0 && segments[0] == Workspace[1..];
    }
}
