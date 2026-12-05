using DocExtraction.Application.DTOs;

namespace DocExtraction.Application.Interfaces;

public interface IMasterDataService
{
    MasterDataLookupResult LookupPort(string rawPortName);
    MasterDataLookupResult LookupContainerType(string rawContainerType);
}
