namespace FarmStats.API.Data.Entities;

public sealed class AnimalAcquisition
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid AnimalId { get; set; }

    public AnimalAcquisitionType AcquisitionType { get; set; }

    public DateOnly? AcquisitionDate { get; set; }

    public string? Source { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset RecordedAtUtc { get; set; }
}