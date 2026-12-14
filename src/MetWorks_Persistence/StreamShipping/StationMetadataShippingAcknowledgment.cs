namespace MetWorks.Persistence.StreamShipping;

public sealed record StationMetadataShippingAcknowledgment
{
    /// <summary>Creates an acknowledgement for a shipped station metadata batch.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="generation"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="generation"/> is empty or whitespace.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Either row ID is not positive, or <paramref name="lastAckedRowId"/> exceeds <paramref name="lastShippedRowId"/>.
    /// </exception>
    public StationMetadataShippingAcknowledgment(string generation, long lastShippedRowId, long lastAckedRowId)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentException.ThrowIfNullOrWhiteSpace(generation);
        if (lastShippedRowId <= 0)
            throw new ArgumentOutOfRangeException(nameof(lastShippedRowId));
        if (lastAckedRowId <= 0 || lastAckedRowId > lastShippedRowId)
            throw new ArgumentOutOfRangeException(nameof(lastAckedRowId));

        Generation = generation;
        LastShippedRowId = lastShippedRowId;
        LastAckedRowId = lastAckedRowId;
    }

    public string Generation { get; }
    public long LastShippedRowId { get; }
    public long LastAckedRowId { get; }
}
