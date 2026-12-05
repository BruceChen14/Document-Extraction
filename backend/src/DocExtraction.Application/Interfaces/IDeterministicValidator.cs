using DocExtraction.Application.DTOs;
using DocExtraction.Domain.Validation;

namespace DocExtraction.Application.Interfaces;

public interface IDeterministicValidator
{
    ValidationResult Validate(
        string draftOrReviewJson,
        DocumentRepresentationDto representation,
        string expectedSchema,
        string expectedSchemaVersion,
        SiV1ValidationRulesConfig? rulesOverride = null,
        bool allowManualOrigin = false);
}
