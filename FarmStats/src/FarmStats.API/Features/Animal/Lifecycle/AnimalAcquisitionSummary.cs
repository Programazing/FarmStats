using FarmStats.API.Data.Entities;

namespace FarmStats.API.Features.Animal.Lifecycle;

public sealed class AnimalAcquisitionSummary
{
    public Guid Id { get; init; }

    public AnimalAcquisitionType AcquisitionType { get; init; }

    public DateOnly? AcquisitionDate { get; init; }

    public string? Source { get; init; }

    public string? Notes { get; init; }

    public DateTimeOffset RecordedAtUtc { get; init; }
}