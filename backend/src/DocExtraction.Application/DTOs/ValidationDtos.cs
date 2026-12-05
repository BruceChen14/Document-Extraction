using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.DTOs;

public class SiV1ValidationRulesConfig
{
    public string Schema { get; set; } = "SI_V1";
    public string SchemaVersion { get; set; } = "1.0";
    public string ValidatorVersion { get; set; } = "1.0";
    public List<string> RequiredFields { get; set; } = new()
    {
        "bookingNo", "shipper", "consignee", "portOfLoading", "portOfDischarge", "containers"
    };
    public List<string> OptionalFields { get; set; } = new()
    {
        "notifyParty", "totalGrossWeight"
    };
    public CrossFieldRulesConfig CrossFieldRules { get; set; } = new();
}

public class CrossFieldRulesConfig
{
    public bool CheckDuplicateContainerNo { get; set; } = true;
    public bool RequirePolNotEqualPod { get; set; } = false;
    public bool RequireTotalGrossWeightMatchesSum { get; set; } = false;
    public double TotalWeightToleranceKg { get; set; } = 1.0;
    public double? MaxContainerWeightKg { get; set; } = null;
}

public class MasterDataLookupResult
{
    public bool Found { get; set; }
    public bool IsAmbiguous { get; set; }
    public string? NormalizedCode { get; set; }
    public string? CanonicalName { get; set; }
    public List<string> CandidateCodes { get; set; } = new();
}

public class WeightParseResult
{
    public bool Success { get; set; }
    public double? OriginalNumber { get; set; }
    public string? NormalizedUnit { get; set; }
    public double? WeightKg { get; set; }
    public string? ErrorMessage { get; set; }
}

public class ValidateDocumentApiResponse
{
    public string DocId { get; set; } = "";
    public string Status { get; set; } = "";
    public string ValidatorVersion { get; set; } = "1.0";
    public bool IsAutoApprovable { get; set; }
    public int BlockingErrorCount { get; set; }
    public int WarningCount { get; set; }
    public List<ValidationIssue> Issues { get; set; } = new();
    public string? FinalJson { get; set; }
}

public class FinalExtractionPayload
{
    public string Schema { get; set; } = "SI_V1";
    public string SchemaVersion { get; set; } = "1.0";
    public string ValidatorVersion { get; set; } = "1.0";
    public SiV1NormalizedData Data { get; set; } = new();
    public Dictionary<string, FieldProvenance> Provenance { get; set; } = new();
}

public class SiV1NormalizedData
{
    public string? BookingNo { get; set; }
    public string? Shipper { get; set; }
    public string? Consignee { get; set; }
    public string? NotifyParty { get; set; }
    public NormalizedPortDto? PortOfLoading { get; set; }
    public NormalizedPortDto? PortOfDischarge { get; set; }
    public string? TotalGrossWeightRaw { get; set; }
    public double? TotalGrossWeightKg { get; set; }
    public List<NormalizedContainerDto> Containers { get; set; } = new();
}

public class NormalizedPortDto
{
    public string RawValue { get; set; } = "";
    public string? Unlocode { get; set; }
}

public class NormalizedContainerDto
{
    public string? ContainerNo { get; set; }
    public string? IsoTypeRaw { get; set; }
    public string? IsoType { get; set; }
    public string? GrossWeightRaw { get; set; }
    public double? GrossWeightKg { get; set; }
}

public class FieldProvenance
{
    public string Origin { get; set; } = "MODEL"; // MODEL | MANUAL
    public string? RawValue { get; set; }
    public List<EvidenceProvenanceItem> Evidence { get; set; } = new();
}

public class EvidenceProvenanceItem
{
    public string? BlockId { get; set; }
    public string? Quote { get; set; }
    public int? Page { get; set; }
    public List<double>? Bbox { get; set; }
}
