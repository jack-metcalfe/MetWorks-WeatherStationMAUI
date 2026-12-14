namespace MetWorks.Persistence.StreamShipping;

/// <summary>Identifies the station metadata generation prepared for shipping.</summary>
/// <exception cref="ArgumentNullException">The generation is null.</exception>
/// <exception cref="ArgumentException">The generation is empty or whitespace.</exception>
public sealed record StationMetadataShippingPreparation(string Generation)
{
    private string _generation = ValidateGeneration(Generation);

    public string Generation
    {
        get => _generation;
        init => _generation = ValidateGeneration(value);
    }

    private static string ValidateGeneration(string generation)
    {
        ArgumentNullException.ThrowIfNull(generation);
        ArgumentException.ThrowIfNullOrWhiteSpace(generation);
        return generation;
    }
}
