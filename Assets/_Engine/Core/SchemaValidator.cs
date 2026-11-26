using System;
using System.Collections.Generic;
using System.Reflection;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Cnc.Core
{
    /// <summary>
    /// Validates strict v1 schemaVersion, required 'id', flags unknown/misspelled JSON keys recursively,
    /// and deserializes into immutable C# spec records.
    /// </summary>
    public static class SchemaValidator
    {
        public const int CurrentSchemaVersion = 1;

        private static readonly JsonSerializerSettings StrictSettings = new JsonSerializerSettings
        {
            MissingMemberHandling = MissingMemberHandling.Ignore,
            NullValueHandling = NullValueHandling.Include,
            MaxDepth = PackFileSystem.MaxJsonDepth
        };

        private static readonly Dictionary<Type, HashSet<string>> KnownKeysCache = new Dictionary<Type, HashSet<string>>();
        private static readonly HashSet<string> GlobalMetaKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "$schema", "$comment", "$mergeBy", "$items", "$remove"
        };

        public static T ValidateAndDeserialize<T>(
            JObject document,
            string source,
            DiagnosticSink diagnostics = null,
            int expectedVersion = CurrentSchemaVersion) where T : class
        {
            if (document == null)
            {
                diagnostics?.Error(CncErrorCodes.JsonParseFailed, source, "JSON document is null.");
                return null;
            }

            int version = document.Value<int?>("schemaVersion") ?? 0;
            if (version != expectedVersion)
            {
                diagnostics?.Error(
                    CncErrorCodes.SchemaVersionInvalid,
                    source,
                    $"Invalid 'schemaVersion' (got {version}, expected {expectedVersion}).");
                return null;
            }

            if (typeof(IIdentifiableSpec).IsAssignableFrom(typeof(T)))
            {
                string id = document.Value<string>("id");
                if (string.IsNullOrWhiteSpace(id))
                {
                    diagnostics?.Error(
                        CncErrorCodes.MissingRequiredId,
                        source,
                        $"Missing required non-empty 'id' on {typeof(T).Name}.");
                    return null;
                }
            }

            AuditUnknownKeys(typeof(T), document, source, string.Empty, diagnostics);

            try
            {
                var serializer = JsonSerializer.Create(StrictSettings);
                return document.ToObject<T>(serializer);
            }
            catch (Exception ex)
            {
                diagnostics?.Error(
                    CncErrorCodes.JsonParseFailed,
                    source,
                    $"Failed to deserialize {typeof(T).Name}: {ex.Message}");
                return null;
            }
        }

        private static void AuditUnknownKeys(
            Type targetType,
            JObject obj,
            string source,
            string pathPrefix,
            DiagnosticSink diagnostics,
            int depth = 0)
        {
            if (diagnostics == null || targetType == null || obj == null || depth > PackFileSystem.MaxJsonDepth)
            {
                return;
            }

            if (IsDictionaryType(targetType))
            {
                return;
            }

            var knownKeys = GetKnownJsonKeys(targetType);
            foreach (var prop in obj.Properties())
            {
                if (GlobalMetaKeys.Contains(prop.Name))
                {
                    continue;
                }

                string fullPath = string.IsNullOrEmpty(pathPrefix) ? prop.Name : $"{pathPrefix}.{prop.Name}";
                if (!knownKeys.Contains(prop.Name))
                {
                    diagnostics.Warning(
                        CncErrorCodes.UnknownJsonField,
                        source,
                        $"Unknown or misspelled field '{fullPath}' on {targetType.Name}.");
                    continue;
                }

                if (prop.Value is JObject nestedObj)
                {
                    Type memberType = GetMemberType(targetType, prop.Name);
                    if (memberType != null && memberType.IsClass && memberType != typeof(string) && !IsDictionaryType(memberType))
                    {
                        AuditUnknownKeys(memberType, nestedObj, source, fullPath, diagnostics, depth + 1);
                    }
                }
                else if (prop.Value is JArray nestedArr)
                {
                    Type memberType = GetMemberType(targetType, prop.Name);
                    Type elemType = GetCollectionElementType(memberType);
                    if (elemType != null && elemType.IsClass && elemType != typeof(string) && !IsDictionaryType(elemType))
                    {
                        for (int i = 0; i < nestedArr.Count; i++)
                        {
                            if (nestedArr[i] is JObject itemObj)
                            {
                                AuditUnknownKeys(elemType, itemObj, source, $"{fullPath}[{i}]", diagnostics, depth + 1);
                            }
                        }
                    }
                }
            }
        }

        private static HashSet<string> GetKnownJsonKeys(Type type)
        {
            lock (KnownKeysCache)
            {
                if (KnownKeysCache.TryGetValue(type, out var cached))
                {
                    return cached;
                }

                var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                foreach (var prop in type.GetProperties(flags))
                {
                    var jp = prop.GetCustomAttribute<JsonPropertyAttribute>();
                    if (jp != null && !string.IsNullOrEmpty(jp.PropertyName))
                    {
                        keys.Add(jp.PropertyName);
                    }
                    keys.Add(prop.Name);
                }

                foreach (var field in type.GetFields(flags))
                {
                    var jp = field.GetCustomAttribute<JsonPropertyAttribute>();
                    if (jp != null && !string.IsNullOrEmpty(jp.PropertyName))
                    {
                        keys.Add(jp.PropertyName);
                    }
                    if (field.IsPublic)
                    {
                        keys.Add(field.Name);
                    }
                }

                KnownKeysCache[type] = keys;
                return keys;
            }
        }

        private static Type GetMemberType(Type type, string jsonName)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            foreach (var prop in type.GetProperties(flags))
            {
                var jp = prop.GetCustomAttribute<JsonPropertyAttribute>();
                if ((jp != null && string.Equals(jp.PropertyName, jsonName, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(prop.Name, jsonName, StringComparison.OrdinalIgnoreCase))
                {
                    return prop.PropertyType;
                }
            }

            foreach (var field in type.GetFields(flags))
            {
                var jp = field.GetCustomAttribute<JsonPropertyAttribute>();
                if ((jp != null && string.Equals(jp.PropertyName, jsonName, StringComparison.OrdinalIgnoreCase)) ||
                    string.Equals(field.Name, jsonName, StringComparison.OrdinalIgnoreCase))
                {
                    return field.FieldType;
                }
            }

            return null;
        }

        private static bool IsDictionaryType(Type type)
        {
            if (typeof(System.Collections.IDictionary).IsAssignableFrom(type))
            {
                return true;
            }

            foreach (var iface in type.GetInterfaces())
            {
                if (iface.IsGenericType)
                {
                    var def = iface.GetGenericTypeDefinition();
                    if (def == typeof(IDictionary<,>) || def == typeof(IReadOnlyDictionary<,>))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static Type GetCollectionElementType(Type type)
        {
            if (type == null || type == typeof(string)) return null;
            if (type.IsArray) return type.GetElementType();
            if (type.IsGenericType)
            {
                var args = type.GetGenericArguments();
                if (args.Length == 1) return args[0];
            }

            foreach (var iface in type.GetInterfaces())
            {
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                {
                    return iface.GetGenericArguments()[0];
                }
            }

            return null;
        }
    }
}
