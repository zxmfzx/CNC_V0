using System.IO;
using Cnc.Core;
using UnityEngine;

namespace Cnc.Rendering
{
    public static class ContentPacksPathResolver
    {
        public static string ResolveDefaultRoot()
        {
            // Editor: Application.dataPath == <ProjectRoot>/Assets
            // Player: Application.dataPath == <ExeDir>/<AppName>_Data
            // Walk up to 4 parent directories so both shipping builds (<ExeDir>/ContentPacks)
            // and local dev builds (Builds/CNC_V0_Win64/ -> <ProjectRoot>/ContentPacks) resolve automatically.
            var dir = Directory.GetParent(Application.dataPath);
            string fallback = dir != null
                ? Path.Combine(dir.FullName, "ContentPacks")
                : Path.Combine(Application.dataPath, "..", "ContentPacks");

            for (int depth = 0; depth < 4 && dir != null; depth++)
            {
                string candidate = Path.Combine(dir.FullName, "ContentPacks");
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
            return fallback;
        }

        public static string ResolveMatchLogsDirectory()
        {
            var parent = Directory.GetParent(Application.dataPath);
            return parent != null
                ? Path.Combine(parent.FullName, "Logs", "Matches")
                : Path.Combine(Application.dataPath, "..", "Logs", "Matches");
        }
    }

    public static class UnityObjectReleaser
    {
        public static void Release(Object obj)
        {
            if (obj == null) return;
            if (Application.isPlaying)
            {
                Object.Destroy(obj);
            }
            else
            {
                Object.DestroyImmediate(obj);
            }
        }
    }

    public sealed class UnityCncLogger : ICncLogger
    {
        public void Log(DiagnosticEntry entry)
        {
            switch (entry.Severity)
            {
                case DiagnosticSeverity.Error:
                    Debug.LogError(entry.ToString());
                    break;
                case DiagnosticSeverity.Warning:
                    Debug.LogWarning(entry.ToString());
                    break;
                default:
                    Debug.Log(entry.ToString());
                    break;
            }
        }
    }
}
