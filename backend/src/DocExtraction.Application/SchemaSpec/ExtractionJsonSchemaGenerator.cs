using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;

namespace DocExtraction.Application.SchemaSpec;

/// <summary>
/// Deterministically generates a strict Draft 2020-12 JSON Schema for LLM structured output (Ollama format)
/// and schema inspection directly from a single DocumentSchemaSpec (spec.json).
/// </summary>
public static class ExtractionJsonSchemaGenerator
{
    private static readonly JsonSerializerOptions PrettyOptions = new()
    {
        WriteIndented = true,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    public static string Generate(DocumentSchemaSpec spec)
    {
        var root = new JsonObject
        {
            ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
            ["title"] = $"{spec.TargetSchema} Extraction Draft Contract",
            ["description"] = string.IsNullOrWhiteSpace(spec.Description)
                ? $"{spec.DisplayName} evidence-based raw extraction output contract. LLM outputs rawValue only; normalization is performed deterministically by C#."
                : spec.Description,
            ["type"] = "object",
            ["additionalProperties"] = false
        };

        var requiredArray = new JsonArray { "schema", "schemaVersion" };
        foreach (var field in spec.Header.Fields)
        {
            requiredArray.Add(field.Key);
        }
        foreach (var group in spec.ChildGroups)
        {
            requiredArray.Add(group.Key);
        }
        root["required"] = requiredArray;

        var defs = new JsonObject
        {
            ["evidenceItem"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray { "blockId", "quote" },
                ["properties"] = new JsonObject
                {
                    ["blockId"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Exact TARGET block ID from <TARGET_DOCUMENT> without the TARGET: prefix, e.g. P1_B01, P1_T1_R2_C1, E_BODY_B001, W_B001."
                    },
                    ["quote"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["description"] = "Verbatim substring quoted from the referenced TARGET block text."
                    }
                }
            },
            ["extractionField"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray { "rawValue", "status", "evidence" },
                ["properties"] = new JsonObject
                {
                    ["rawValue"] = new JsonObject
                    {
                        ["type"] = new JsonArray { "string", "null" },
                        ["description"] = "Exact raw text value extracted from the document without unit or code conversion. Must be null when status is NOT_FOUND, UNREADABLE, or AMBIGUOUS."
                    },
                    ["status"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray { "PRESENT", "NOT_FOUND", "UNREADABLE", "AMBIGUOUS" }
                    },
                    ["evidence"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["$ref"] = "#/$defs/evidenceItem" }
                    }
                }
            }
        };

        foreach (var group in spec.ChildGroups)
        {
            var itemProps = new JsonObject();
            var itemRequired = new JsonArray();
            foreach (var subField in group.Fields)
            {
                itemRequired.Add(subField.Key);
                var fieldRef = new JsonObject { ["$ref"] = "#/$defs/extractionField" };
                if (!string.IsNullOrWhiteSpace(subField.Description))
                {
                    fieldRef["description"] = subField.Description;
                }
                itemProps[subField.Key] = fieldRef;
            }

            defs[$"{group.Key}Item"] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = itemRequired,
                ["properties"] = itemProps
            };
        }

        root["$defs"] = defs;

        var properties = new JsonObject
        {
            ["schema"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray { spec.TargetSchema }
            },
            ["schemaVersion"] = new JsonObject
            {
                ["type"] = "string",
                ["enum"] = new JsonArray { spec.SchemaVersion }
            }
        };

        foreach (var field in spec.Header.Fields)
        {
            var fieldObj = new JsonObject { ["$ref"] = "#/$defs/extractionField" };
            if (!string.IsNullOrWhiteSpace(field.Description))
            {
                fieldObj["description"] = field.Description;
            }
            properties[field.Key] = fieldObj;
        }

        foreach (var group in spec.ChildGroups)
        {
            properties[group.Key] = new JsonObject
            {
                ["type"] = "object",
                ["additionalProperties"] = false,
                ["required"] = new JsonArray { "status", "items", "evidence" },
                ["properties"] = new JsonObject
                {
                    ["status"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray { "PRESENT", "NOT_FOUND", "UNREADABLE", "AMBIGUOUS" }
                    },
                    ["items"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["$ref"] = $"#/$defs/{group.Key}Item" }
                    },
                    ["evidence"] = new JsonObject
                    {
                        ["type"] = "array",
                        ["items"] = new JsonObject { ["$ref"] = "#/$defs/evidenceItem" }
                    }
                }
            };
        }

        root["properties"] = properties;

        return root.ToJsonString(PrettyOptions);
    }

    /// <summary>
    /// Generates an empty skeleton sample of the LLM extraction output JSON format (used by DDL Onboarding Preview).
    /// </summary>
    public static string GenerateSampleOutputPreview(DocumentSchemaSpec spec)
    {
        var root = new JsonObject
        {
            ["schema"] = spec.TargetSchema,
            ["schemaVersion"] = spec.SchemaVersion
        };

        foreach (var field in spec.Header.Fields)
        {
            root[field.Key] = new JsonObject
            {
                ["rawValue"] = field.Required ? $"<{field.Label}>" : null,
                ["status"] = field.Required ? "PRESENT" : "NOT_FOUND",
                ["evidence"] = field.Required
                    ? new JsonArray
                    {
                        new JsonObject
                        {
                            ["blockId"] = "P1_B01",
                            ["quote"] = $"<{field.Label} verbatim quote>"
                        }
                    }
                    : new JsonArray()
            };
        }

        foreach (var group in spec.ChildGroups)
        {
            var sampleItem = new JsonObject();
            foreach (var sub in group.Fields)
            {
                sampleItem[sub.Key] = new JsonObject
                {
                    ["rawValue"] = sub.Required ? $"<{sub.Label}>" : null,
                    ["status"] = sub.Required ? "PRESENT" : "NOT_FOUND",
                    ["evidence"] = sub.Required
                        ? new JsonArray
                        {
                            new JsonObject
                            {
                                ["blockId"] = "P1_T1_R2_C1",
                                ["quote"] = $"<{sub.Label} verbatim quote>"
                            }
                        }
                        : new JsonArray()
                };
            }

            root[group.Key] = new JsonObject
            {
                ["status"] = "PRESENT",
                ["items"] = new JsonArray { sampleItem },
                ["evidence"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["blockId"] = "P1_T1_R1_C1",
                        ["quote"] = $"<{group.Label} table header>"
                    }
                }
            };
        }

        return root.ToJsonString(PrettyOptions);
    }
}
