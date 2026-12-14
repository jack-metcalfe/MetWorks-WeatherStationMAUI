using System;
using System.Threading;
using System.Threading.Tasks;

namespace MetWorks.Persistence.StreamShipping;

/// <summary>
/// Coordinates station metadata shipping progress with the current metadata table generation.
/// </summary>
/// <remarks>
/// A generation identifies the current incarnation of the station metadata table. Preparing for
/// shipping reconciles persisted progress with that generation; repeating preparation for the same
/// generation does not reset progress. Acknowledgements are applied only while the supplied
/// generation still matches both the current table generation and the generation prepared for this
/// installation. Progress updates are monotonic, so retries cannot move shipped or acknowledged row
/// IDs backwards.
/// </remarks>
public interface IStationMetadataShippingRepository
{
    /// <summary>
    /// Reconciles this installation's shipping progress with the current station metadata generation.
    /// </summary>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>
    /// The current generation to associate with a batch, or <see langword="null"/> if the station
    /// metadata table does not exist when checked.
    /// </returns>
    Task<StationMetadataShippingPreparation?> PrepareStationMetadataShippingAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Records shipping progress if the acknowledgement belongs to the still-current generation.
    /// </summary>
    /// <param name="acknowledgement">
    /// The generation used to prepare the batch, its last shipped row ID, and the server's acknowledged
    /// row ID. <see cref="StationMetadataShippingAcknowledgment"/> validates these values on construction:
    /// it throws <see cref="ArgumentNullException"/> for a null generation,
    /// <see cref="ArgumentException"/> for an empty or whitespace generation, and
    /// <see cref="ArgumentOutOfRangeException"/> if either row ID is not positive or the acknowledged
    /// row ID exceeds the shipped row ID. Invalid values therefore cannot be passed to this method.
    /// </param>
    /// <param name="cancellationToken">A token that cancels the operation.</param>
    /// <returns>
    /// <see langword="true"/> if progress was recorded; <see langword="false"/> if the metadata table
    /// does not exist when checked, or either the current table generation or this installation's
    /// prepared generation no longer matches the acknowledgement. Repeated or older acknowledgements
    /// do not decrease stored progress.
    /// </returns>
    /// <exception cref="ArgumentNullException"><paramref name="acknowledgement"/> is null.</exception>
    Task<bool> TryAcknowledgeStationMetadataShippingAsync(
        StationMetadataShippingAcknowledgment acknowledgement,
        CancellationToken cancellationToken);
}
