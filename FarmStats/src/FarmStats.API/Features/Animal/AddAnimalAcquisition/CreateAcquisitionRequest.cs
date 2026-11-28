using FarmStats.API.Data.Entities;
using FastEndpoints;

namespace FarmStats.API.Features.Animal.AddAnimalAcquisition;

public sealed class CreateAcquisitionRequest
{
    public AnimalAcquisitionType? AcquisitionType { get; set; }

    public DateOnly? AcquisitionDate { get; set; }

    public string? Source { get; set; }

    public string? Notes { get; set; }
}

public sealed class CreateAnimalAcquisitionResponse
{
    public Guid Id { get; init; }

    public Guid Revision { get; init; }

    public Guid AcquisitionId { get; init; }

    public AnimalAcquisitionType AcquisitionType { get; init; }

    public DateOnly? AcquisitionDate { get; init; }

    public string? Source { get; init; }

    public string? Notes { get; init; }

    public DateTimeOffset RecordedAtUtc { get; init; }
}

public sealed class Validator : Validator<CreateAcquisitionRequest>
{
    public Validator()
    {
        RuleFor(req => req.AcquisitionType)
            .NotNull()
            .WithMessage("AcquisitionType is required when acquisition object is supplied.")
            .IsInEnum()
            .WithMessage("AcquisitionType must be a valid value (0 = Unknown, 1 = BornOnFarm, 2 = Purchased, 3 = Gifted, 4 = TransferredIn).");

        RuleFor(req => req.AcquisitionDate)
            .Must((req, date) => !date.HasValue || date.Value <= DateOnly.FromDateTime(DateTime.UtcNow))
            .WithMessage("Acquisition date cannot be in the future (UTC).");

        RuleFor(req => req.Source)
            .Must(BeNullOrValidLength)
            .WithMessage("Source cannot exceed 2000 characters after trimming.")
            .Must(NotBeWhitespaceOnly)
            .WithMessage("Source cannot be empty or whitespace only.");

        RuleFor(req => req.Notes)
            .Must(BeNullOrValidLength)
            .WithMessage("Notes cannot exceed 2000 characters after trimming.")
            .Must(NotBeWhitespaceOnly)
            .WithMessage("Notes cannot be empty or whitespace only.");
    }

    private static bool BeNullOrValidLength(string? value)
    {
        if (value is null) return true;
        var trimmed = value.Trim();
        return trimmed.Length <= 2000;
    }

    private static bool NotBeWhitespaceOnly(string? value)
    {
        if (value is null) return true;
        return !string.IsNullOrWhiteSpace(value);
    }
}