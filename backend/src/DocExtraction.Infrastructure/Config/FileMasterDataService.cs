using System.Text.Json;
using System.Text.RegularExpressions;
using DocExtraction.Application.DTOs;
using DocExtraction.Application.Interfaces;

namespace DocExtraction.Infrastructure.Config;

public class FileMasterDataService : IMasterDataService
{
    private class PortEntry
    {
        public string Unlocode { get; set; } = "";
        public string CanonicalName { get; set; } = "";
        public List<string> Aliases { get; set; } = new();
    }

    private class ContainerTypeEntry
    {
        public string IsoCode { get; set; } = "";
        public string Description { get; set; } = "";
        public List<string> Aliases { get; set; } = new();
    }

    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    private readonly Dictionary<string, List<(string Code, string Name)>> _portAliasMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<(string Code, string Name)>> _containerTypeAliasMap = new(StringComparer.OrdinalIgnoreCase);

    public FileMasterDataService(IExtractionConfigProvider configProvider)
    {
        LoadPorts(configProvider.ResolveMasterDataPath("ports.json"));
        LoadContainerTypes(configProvider.ResolveMasterDataPath("container_types.json"));
    }

    public MasterDataLookupResult LookupPort(string rawPortName)
    {
        return Lookup(_portAliasMap, rawPortName);
    }

    public MasterDataLookupResult LookupContainerType(string rawContainerType)
    {
        return Lookup(_containerTypeAliasMap, rawContainerType);
    }

    public MasterDataLookupResult Lookup(string dictionaryName, string rawValue)
    {
        return dictionaryName.Trim().ToLowerInvariant() switch
        {
            "ports" or "port" => LookupPort(rawValue),
            "container_types" or "containertypes" => LookupContainerType(rawValue),
            _ => new MasterDataLookupResult { Found = false }
        };
    }

    private static MasterDataLookupResult Lookup(Dictionary<string, List<(string Code, string Name)>> map, string rawValue)
    {
        var key = NormalizeKey(rawValue);
        if (string.IsNullOrEmpty(key) || !map.TryGetValue(key, out var matches) || matches.Count == 0)
        {
            return new MasterDataLookupResult { Found = false, IsAmbiguous = false };
        }

        var distinctCodes = matches
            .GroupBy(m => m.Code, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (distinctCodes.Count > 1)
        {
            return new MasterDataLookupResult
            {
                Found = true,
                IsAmbiguous = true,
                CandidateCodes = distinctCodes.Select(d => d.Code).ToList()
            };
        }

        return new MasterDataLookupResult
        {
            Found = true,
            IsAmbiguous = false,
            NormalizedCode = distinctCodes[0].Code,
            CanonicalName = distinctCodes[0].Name,
            CandidateCodes = new List<string> { distinctCodes[0].Code }
        };
    }

    private void LoadPorts(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        var entries = JsonSerializer.Deserialize<List<PortEntry>>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        if (entries == null) return;

        foreach (var e in entries)
        {
            var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                e.Unlocode,
                e.CanonicalName
            };
            foreach (var alias in e.Aliases)
            {
                allKeys.Add(alias);
            }

            foreach (var rawKey in allKeys)
            {
                var k = NormalizeKey(rawKey);
                if (string.IsNullOrEmpty(k)) continue;
                if (!_portAliasMap.TryGetValue(k, out var list))
                {
                    list = new List<(string, string)>();
                    _portAliasMap[k] = list;
                }
                list.Add((e.Unlocode, e.CanonicalName));
            }
        }
    }

    private void LoadContainerTypes(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;

        var entries = JsonSerializer.Deserialize<List<ContainerTypeEntry>>(File.ReadAllText(path), new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });
        if (entries == null) return;

        foreach (var e in entries)
        {
            var allKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { e.IsoCode };
            foreach (var alias in e.Aliases)
            {
                allKeys.Add(alias);
            }

            foreach (var rawKey in allKeys)
            {
                var k = NormalizeKey(rawKey);
                if (string.IsNullOrEmpty(k)) continue;
                if (!_containerTypeAliasMap.TryGetValue(k, out var list))
                {
                    list = new List<(string, string)>();
                    _containerTypeAliasMap[k] = list;
                }
                list.Add((e.IsoCode, e.Description));
            }
        }
    }

    private static string NormalizeKey(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        return WhitespaceRegex.Replace(value.Trim().ToUpperInvariant(), " ");
    }
}
