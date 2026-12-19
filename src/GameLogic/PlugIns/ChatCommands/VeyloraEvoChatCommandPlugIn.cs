// <copyright file="VeyloraEvoChatCommandPlugIn.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.ChatCommands;

using System.Runtime.InteropServices;
using MUnique.OpenMU.DataModel.Configuration.Quests;
using MUnique.OpenMU.GameLogic.Views.Quest;
using MUnique.OpenMU.Interfaces;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// A GM-only chat command (<c>/evo</c>) that advances a character to its next class evolution tier (e.g. DK -> BK -> BM).
/// </summary>
[Guid("E9B4C712-3D51-4A88-9F20-6C4E8A1D0373")]
[PlugIn]
[Display(Name = "Veylora Class Evolution Command", Description = "GM-only command to advance class evolution (/evo [character]).")]
[ChatCommandHelp(Command, CharacterStatus.GameMaster)]
public sealed class VeyloraEvoChatCommandPlugIn : IChatCommandPlugIn
{
    private const string Command = "/evo";

    /// <inheritdoc />
    public string Key => Command;

    /// <inheritdoc />
    public CharacterStatus MinCharacterStatusRequirement => CharacterStatus.GameMaster;

    /// <inheritdoc />
    public async ValueTask HandleCommandAsync(Player player, string command)
    {
        var lang = player.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
        var parts = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var target = player;
        if (parts.Length > 1)
        {
            var charName = parts[1].Trim();
            target = player.GameContext.GetPlayerByCharacterName(charName);
            if (target?.SelectedCharacter is null
                || !target.SelectedCharacter.Name.Equals(charName, StringComparison.OrdinalIgnoreCase))
            {
                await player.ShowBlueMessageAsync(lang switch
                {
                    "tr" => $"[GM /evo] '{charName}' karakteri cevrimici degil.",
                    "ru" => $"[GM /evo] Персонаж '{charName}' не в сети.",
                    "es" => $"[GM /evo] El personaje '{charName}' no esta en linea.",
                    "pt" => $"[GM /evo] O personagem '{charName}' nao esta online.",
                    _ => $"[GM /evo] Character '{charName}' is not online.",
                }).ConfigureAwait(false);
                return;
            }
        }

        if (target.SelectedCharacter is not { } character || character.CharacterClass is not { } previousClass)
        {
            return;
        }

        if (previousClass.NextGenerationClass is not { } nextClass)
        {
            await player.ShowBlueMessageAsync(lang switch
            {
                "tr" => $"[GM /evo] {character.Name} zaten son sinif evriminde ({previousClass.Name}).",
                "ru" => $"[GM /evo] {character.Name} уже на максимальной эволюции ({previousClass.Name}).",
                "es" => $"[GM /evo] {character.Name} ya esta en su evolucion maxima ({previousClass.Name}).",
                "pt" => $"[GM /evo] {character.Name} ja esta na evolucao maxima ({previousClass.Name}).",
                _ => $"[GM /evo] {character.Name} is already at maximum evolution ({previousClass.Name}).",
            }).ConfigureAwait(false);
            return;
        }

        character.CharacterClass = nextClass;
        target.ApplyCharacterClassChange(previousClass);

        var rewardType = nextClass.IsMasterClass
            ? QuestRewardType.CharacterEvolutionSecondToThird
            : QuestRewardType.CharacterEvolutionFirstToSecond;
        await target.ForEachWorldObserverAsync<ILegacyQuestRewardPlugIn>(
            p => p.ShowAsync(target, rewardType, 0, null),
            true).ConfigureAwait(false);
        await target.SaveProgressAsync().ConfigureAwait(false);

        await player.ShowBlueMessageAsync(lang switch
        {
            "tr" => $"[GM /evo] {character.Name} sinif atladi: {previousClass.Name} -> {nextClass.Name}!",
            "ru" => $"[GM /evo] {character.Name} эволюционировал(а): {previousClass.Name} -> {nextClass.Name}!",
            "es" => $"[GM /evo] {character.Name} evoluciono: {previousClass.Name} -> {nextClass.Name}!",
            "pt" => $"[GM /evo] {character.Name} evoluiu: {previousClass.Name} -> {nextClass.Name}!",
            _ => $"[GM /evo] {character.Name} evolved: {previousClass.Name} -> {nextClass.Name}!",
        }).ConfigureAwait(false);
        if (!ReferenceEquals(target, player))
        {
            var tLang = target.Culture.TwoLetterISOLanguageName.ToLowerInvariant();
            await target.ShowBlueMessageAsync(tLang switch
            {
                "tr" => $"[GM /evo] {character.Name} sinif atladi: {previousClass.Name} -> {nextClass.Name}! (Arayuz yenilenmezse cikis-giris yapin)",
                "ru" => $"[GM /evo] {character.Name} эволюционировал(а): {previousClass.Name} -> {nextClass.Name}! (Перезайдите для обновления UI)",
                "es" => $"[GM /evo] {character.Name} evoluciono: {previousClass.Name} -> {nextClass.Name}! (Reloguea si la UI no se actualiza)",
                "pt" => $"[GM /evo] {character.Name} evoluiu: {previousClass.Name} -> {nextClass.Name}! (Relogue se a UI nao atualizar)",
                _ => $"[GM /evo] {character.Name} evolved: {previousClass.Name} -> {nextClass.Name}! (Please relog if client UI needs refresh)",
            }).ConfigureAwait(false);
        }
    }
}
