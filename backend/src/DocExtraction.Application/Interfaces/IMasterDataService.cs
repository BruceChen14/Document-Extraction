using DocExtraction.Application.DTOs;

namespace DocExtraction.Application.Interfaces;

public interface IMasterDataService
{
    MasterDataLookupResult LookupPort(string rawPortName);
    MasterDataLookupResult LookupContainerType(string rawContainerType);

    MasterDataLookupResult Lookup(string dictionaryName, string rawValue)
    {
        return dictionaryName.Trim().ToLowerInvariant() switch
        {
            "ports" or "port" => LookupPort(rawValue),
            "container_types" or "containertypes" => LookupContainerType(rawValue),
            _ => new MasterDataLookupResult { Found = false }
        };
    }
}
