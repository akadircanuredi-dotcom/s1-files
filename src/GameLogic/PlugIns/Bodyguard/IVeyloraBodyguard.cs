// <copyright file="IVeyloraBodyguard.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;

/// <summary>
/// Marker interface implemented by rented bodyguard bots so EXP distribution,
/// drop ownership, and PvP restriction hooks can identify them cleanly.
/// </summary>
public interface IVeyloraBodyguard
{
    /// <summary>
    /// Gets the owning player who rented this bodyguard.
    /// </summary>
    Player Owner { get; }

    /// <summary>
    /// Gets the persistent rental record identifier.
    /// </summary>
    Guid RentalId { get; }

    /// <summary>
    /// Gets the normalized bodyguard class code (<c>BK</c>, <c>SM</c>, <c>ELF</c>, <c>MG</c>, <c>DL</c>, <c>SUM</c>, <c>RF</c>).
    /// </summary>
    string ClassCode { get; }
}
