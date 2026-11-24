using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Cnc.Core
{
    public enum DiagnosticSeverity
    {
        Info = 0,
        Warning = 1,
        Error = 2
    }

    public static class CncErrorCodes
    {
        public const string PackRootMissing = "CNC-PACK-404";
        public const string PackManifestInvalid = "CNC-PACK-400";
        public const string JsonParseFailed = "CNC-JSON-400";
        public const string UnknownJsonField = "CNC-JSON-UNKNOWN";
        public const string SchemaVersionInvalid = "CNC-SCHEMA-001";
        public const string MissingRequiredId = "CNC-SCHEMA-002";
        public const string InheritanceCycle = "CNC-MERGE-CYCLE";
        public const string InheritanceParentMissing = "CNC-MERGE-404";
        public const string CrossReferenceMissing = "CNC-REF-404";
        public const string MaterialMissing = "CNC-MAT-404";
        public const string TextureMissing = "CNC-TEX-404";
        public const string MeshMissing = "CNC-MESH-404";
        public const string MapDataMissing = "CNC-MAP-404";
        public const string HotReloadReadFailed = "CNC-RELOAD-500";
    }

    public readonly struct DiagnosticEntry
    {
        public readonly DiagnosticSeverity Severity;
        public readonly string Code;
        public readonly string Source;
        public readonly string Message;

        public DiagnosticEntry(DiagnosticSeverity severity, string code, string source, string message)
        {
            Severity = severity;
            Code = code ?? string.Empty;
            Source = source ?? string.Empty;
            Message = message ?? string.Empty;
        }

        public override string ToString() => $"[{Code}] ({Severity}) {Source}: {Message}";
    }

    public interface ICncLogger
    {
        void Log(DiagnosticEntry entry);
    }

    public sealed class DiagnosticSink
    {
        private readonly ConcurrentQueue<DiagnosticEntry> _entries = new ConcurrentQueue<DiagnosticEntry>();
        private readonly ICncLogger _forwardLogger;

        public DiagnosticSink(ICncLogger forwardLogger = null)
        {
            _forwardLogger = forwardLogger;
        }

        public bool HasErrors { get; private set; }
        public bool HasWarnings { get; private set; }

        public void Report(DiagnosticSeverity severity, string code, string source, string message)
        {
            if (severity == DiagnosticSeverity.Error)
            {
                HasErrors = true;
            }
            else if (severity == DiagnosticSeverity.Warning)
            {
                HasWarnings = true;
            }

            var entry = new DiagnosticEntry(severity, code, source, message);
            _entries.Enqueue(entry);
            _forwardLogger?.Log(entry);
        }

        public void Info(string code, string source, string message) =>
            Report(DiagnosticSeverity.Info, code, source, message);

        public void Warning(string code, string source, string message) =>
            Report(DiagnosticSeverity.Warning, code, source, message);

        public void Error(string code, string source, string message) =>
            Report(DiagnosticSeverity.Error, code, source, message);

        public IReadOnlyList<DiagnosticEntry> Snapshot() => _entries.ToArray();

        public void Clear()
        {
            while (_entries.TryDequeue(out _)) { }
            HasErrors = false;
            HasWarnings = false;
        }
    }
}
