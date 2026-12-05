namespace DocExtraction.Application.Interfaces;

public interface IExtractionConfigProvider
{
    string LoadSchemaJson(string targetSchema, string schemaVersion);
    string LoadSystemPrompt(string targetSchema, string promptVersion);
    string? LoadValidationRulesJson(string targetSchema);
    string? ResolveCanonicalSamplesSeedPath(string targetSchema);
    string? ResolveMasterDataPath(string fileName);
}
