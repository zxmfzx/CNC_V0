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
            // In both cases, parent directory holds external ContentPacks/ cleanly outside Assets.
            var parent = Directory.GetParent(Application.dataPath);
            return parent != null
                ? Path.Combine(parent.FullName, "ContentPacks")
                : Path.Combine(Application.dataPath, "..", "ContentPacks");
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
