using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;

namespace Cnc.Core
{
    /// <summary>
    /// DOM-level JSON deep merger with cross-pack overlay, single-parent 'extends' inheritance resolution,
    /// cycle detection, and '$mergeBy' keyed array patching.
    /// </summary>
    public static class JObjectDeepMerger
    {
        public const string MergeByDirective = "$mergeBy";
        public const string ItemsDirective = "$items";

        public static JObject Merge(JObject baseObj, JObject patchObj)
        {
            var result = baseObj != null ? (JObject)baseObj.DeepClone() : new JObject();
            if (patchObj == null)
            {
                return result;
            }

            MergeInto(result, patchObj);
            return result;
        }

        public static void MergeInto(JObject target, JObject patch)
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            if (patch == null)
            {
                return;
            }

            foreach (var prop in patch.Properties())
            {
                string key = prop.Name;
                if (string.Equals(key, "$schema", StringComparison.Ordinal))
                {
                    continue;
                }

                JToken patchVal = prop.Value;
                if (!target.TryGetValue(key, out JToken existingVal))
                {
                    target[key] = UnwrapMergeDirectiveIfNeeded(patchVal);
                    continue;
                }

                // Explicit null overwrites existing value.
                if (patchVal.Type == JTokenType.Null)
                {
                    target[key] = JValue.CreateNull();
                    continue;
                }

                // Keyed array patch wrapper: { "$mergeBy": "id", "$items": [ ... ] }
                if (existingVal is JArray existingArray &&
                    patchVal is JObject patchWrapper &&
                    TryGetMergeByKey(patchWrapper, out string mergeKey, out JArray patchItems))
                {
                    target[key] = MergeArrayByKey(existingArray, patchItems, mergeKey);
                    continue;
                }

                // Inline keyed array patch: [ { "$mergeBy": "id" }, { "id": "a", ... } ]
                if (existingVal is JArray existingArrInline &&
                    patchVal is JArray patchArrInline &&
                    TryExtractInlineMergeBy(patchArrInline, out string inlineKey, out List<JToken> inlineItems))
                {
                    target[key] = MergeArrayByKey(existingArrInline, inlineItems, inlineKey);
                    continue;
                }

                // Recursive object merge.
                if (existingVal is JObject existingObj && patchVal is JObject patchObj)
                {
                    MergeInto(existingObj, patchObj);
                    continue;
                }

                // Default for scalars & regular arrays: replace whole value.
                target[key] = patchVal.DeepClone();
            }
        }

        /// <summary>
        /// Merges pack overlays per logical ID first, then resolves all single-parent 'extends' inheritance
        /// chains with cycle detection and missing-parent reporting.
        /// </summary>
        public static Dictionary<string, JObject> ResolveAll(
            IDictionary<string, List<(string SourcePath, JObject Document)>> layeredById,
            DiagnosticSink diagnostics = null,
            int maxInheritanceDepth = 16)
        {
            var overlaid = new Dictionary<string, (string SourcePath, JObject Document)>(StringComparer.OrdinalIgnoreCase);

            foreach (var kvp in layeredById)
            {
                string id = kvp.Key;
                var layers = kvp.Value;
                if (layers == null || layers.Count == 0)
                {
                    continue;
                }

                JObject merged = new JObject();
                string lastSource = layers[0].SourcePath;
                for (int i = 0; i < layers.Count; i++)
                {
                    MergeInto(merged, layers[i].Document);
                    lastSource = layers[i].SourcePath;
                }

                overlaid[id] = (lastSource, merged);
            }

            var resolved = new Dictionary<string, JObject>(StringComparer.OrdinalIgnoreCase);
            var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var id in overlaid.Keys)
            {
                ResolveSingle(id, overlaid, resolved, visiting, failed, diagnostics, 0, maxInheritanceDepth);
            }

            return resolved;
        }

        private static JObject ResolveSingle(
            string id,
            Dictionary<string, (string SourcePath, JObject Document)> overlaid,
            Dictionary<string, JObject> resolved,
            HashSet<string> visiting,
            HashSet<string> failed,
            DiagnosticSink diagnostics,
            int depth,
            int maxDepth)
        {
            if (resolved.TryGetValue(id, out var cached))
            {
                return cached;
            }

            if (failed.Contains(id))
            {
                return null;
            }

            var entry = overlaid[id];
            if (!visiting.Add(id))
            {
                diagnostics?.Error(
                    CncErrorCodes.InheritanceCycle,
                    entry.SourcePath,
                    $"Circular 'extends' inheritance detected involving '{id}'.");
                failed.Add(id);
                return null;
            }

            if (depth > maxDepth)
            {
                diagnostics?.Error(
                    CncErrorCodes.InheritanceCycle,
                    entry.SourcePath,
                    $"Inheritance depth exceeded limit ({maxDepth}) while resolving '{id}'.");
                visiting.Remove(id);
                failed.Add(id);
                return null;
            }

            string parentId = entry.Document.Value<string>("extends");
            JObject finalDoc;

            if (!string.IsNullOrWhiteSpace(parentId))
            {
                if (!overlaid.ContainsKey(parentId))
                {
                    diagnostics?.Error(
                        CncErrorCodes.InheritanceParentMissing,
                        entry.SourcePath,
                        $"Record '{id}' extends missing parent '{parentId}'.");
                    visiting.Remove(id);
                    failed.Add(id);
                    return null;
                }

                var parentResolved = ResolveSingle(
                    parentId, overlaid, resolved, visiting, failed, diagnostics, depth + 1, maxDepth);

                if (parentResolved == null)
                {
                    visiting.Remove(id);
                    failed.Add(id);
                    return null;
                }

                finalDoc = Merge(parentResolved, entry.Document);
                StripMergeWrappers(finalDoc);
                finalDoc["id"] = id;
                finalDoc["extends"] = parentId;
            }
            else
            {
                finalDoc = (JObject)entry.Document.DeepClone();
                StripMergeWrappers(finalDoc);
            }

            visiting.Remove(id);
            resolved[id] = finalDoc;
            return finalDoc;
        }

        private static bool TryGetMergeByKey(JObject obj, out string mergeKey, out JArray items)
        {
            mergeKey = null;
            items = null;
            if (obj.TryGetValue(MergeByDirective, out var keyToken) &&
                keyToken.Type == JTokenType.String &&
                obj.TryGetValue(ItemsDirective, out var itemsToken) &&
                itemsToken is JArray arr)
            {
                mergeKey = keyToken.Value<string>();
                items = arr;
                return !string.IsNullOrWhiteSpace(mergeKey);
            }

            return false;
        }

        private static bool TryExtractInlineMergeBy(JArray arr, out string mergeKey, out List<JToken> items)
        {
            mergeKey = null;
            items = null;
            if (arr.Count == 0 || !(arr[0] is JObject header))
            {
                return false;
            }

            if (header.Count == 1 &&
                header.TryGetValue(MergeByDirective, out var keyToken) &&
                keyToken.Type == JTokenType.String)
            {
                mergeKey = keyToken.Value<string>();
                if (string.IsNullOrWhiteSpace(mergeKey))
                {
                    return false;
                }

                items = new List<JToken>(arr.Count - 1);
                for (int i = 1; i < arr.Count; i++)
                {
                    items.Add(arr[i]);
                }

                return true;
            }

            return false;
        }

        private static JArray MergeArrayByKey(JArray existing, IEnumerable<JToken> patches, string keyField)
        {
            var output = (JArray)existing.DeepClone();
            var indexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            for (int i = 0; i < output.Count; i++)
            {
                if (output[i] is JObject obj && obj.TryGetValue(keyField, out var keyTok))
                {
                    string keyStr = keyTok.ToString();
                    if (!string.IsNullOrEmpty(keyStr))
                    {
                        indexByKey[keyStr] = i;
                    }
                }
            }

            foreach (var patchToken in patches)
            {
                if (patchToken is JObject patchObj && patchObj.TryGetValue(keyField, out var keyTok))
                {
                    string keyStr = keyTok.ToString();
                    if (!string.IsNullOrEmpty(keyStr) && indexByKey.TryGetValue(keyStr, out int existingIdx))
                    {
                        if (patchObj.Value<bool?>("$remove") == true)
                        {
                            output.RemoveAt(existingIdx);
                            // Rebuild index map after removal.
                            indexByKey.Clear();
                            for (int i = 0; i < output.Count; i++)
                            {
                                if (output[i] is JObject remObj && remObj.TryGetValue(keyField, out var remKey))
                                {
                                    indexByKey[remKey.ToString()] = i;
                                }
                            }
                        }
                        else if (output[existingIdx] is JObject existingObj)
                        {
                            MergeInto(existingObj, patchObj);
                        }
                        continue;
                    }
                }

                output.Add(patchToken.DeepClone());
            }

            return output;
        }

        private static JToken UnwrapMergeDirectiveIfNeeded(JToken token)
        {
            if (token is JObject obj && TryGetMergeByKey(obj, out _, out var items))
            {
                return items.DeepClone();
            }

            if (token is JArray arr && TryExtractInlineMergeBy(arr, out _, out var inlineItems))
            {
                var cleaned = new JArray();
                for (int i = 0; i < inlineItems.Count; i++)
                {
                    cleaned.Add(inlineItems[i].DeepClone());
                }
                return cleaned;
            }

            return token.DeepClone();
        }

        private static void StripMergeWrappers(JObject obj)
        {
            foreach (var prop in obj.Properties())
            {
                if (prop.Value is JObject childObj)
                {
                    if (TryGetMergeByKey(childObj, out _, out var items))
                    {
                        prop.Value = items.DeepClone();
                    }
                    else
                    {
                        StripMergeWrappers(childObj);
                    }
                }
                else if (prop.Value is JArray arr && TryExtractInlineMergeBy(arr, out _, out var inlineItems))
                {
                    var cleaned = new JArray();
                    for (int i = 0; i < inlineItems.Count; i++)
                    {
                        cleaned.Add(inlineItems[i].DeepClone());
                    }
                    prop.Value = cleaned;
                }
            }
        }
    }
}
