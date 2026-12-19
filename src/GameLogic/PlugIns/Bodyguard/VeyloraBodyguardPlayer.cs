// <copyright file="VeyloraBodyguardPlayer.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameLogic.PlugIns.Bodyguard;

using MUnique.OpenMU.DataModel.Entities;
using MUnique.OpenMU.GameLogic.MuHelper;
using MUnique.OpenMU.GameLogic.Offline;

/// <summary>
/// Connectionless rented bodyguard player inheriting <see cref="OfflinePlayer"/> combat/heal/buff AI,
/// controlled strictly by <see cref="VeyloraBodyguardController"/> to guard and follow its owner.
/// </summary>
public sealed class VeyloraBodyguardPlayer : OfflinePlayer, IVeyloraBodyguard
{
    private VeyloraBodyguardController? _controller;

    /// <summary>
    /// Initializes a new instance of the <see cref="VeyloraBodyguardPlayer"/> class.
    /// </summary>
    public VeyloraBodyguardPlayer(
        IGameContext gameContext,
        Player owner,
        Guid rentalId,
        VeyloraBodyguardGearService.BodyguardClassSpec classSpec,
        VeyloraBodyguardConfiguration configuration)
        : base(gameContext)
    {
        this.Owner = owner;
        this.RentalId = rentalId;
        this.ClassSpec = classSpec;
        this.Configuration = configuration;
        this.MuHelperSettings = new BodyguardMuHelperSettings(classSpec.Code, configuration);
    }

    /// <inheritdoc />
    public Player Owner { get; }

    /// <inheritdoc />
    public Guid RentalId { get; }

    /// <inheritdoc />
    public string ClassCode => this.ClassSpec.Code;

    /// <summary>Gets the class metadata for this bodyguard.</summary>
    public VeyloraBodyguardGearService.BodyguardClassSpec ClassSpec { get; }

    /// <summary>Gets the active configuration snapshot.</summary>
    public VeyloraBodyguardConfiguration Configuration { get; }

    /// <summary>Gets or sets the next UTC time an Elf bodyguard is allowed to cast Heal.</summary>
    internal DateTime NextElfHealUtc { get; set; } = DateTime.MinValue;

    /// <summary>Gets or sets the last synchronized owner level.</summary>
    internal int LastSyncedLevel { get; set; }

    /// <inheritdoc />
    public override bool RespawnAndContinue => true;

    /// <inheritdoc />
    protected override bool IsPlayerStoreOpeningAfterEnterSupported => false;

    /// <summary>
    /// Initializes this bodyguard directly from in-memory template entities without DB access.
    /// </summary>
    public async ValueTask<bool> StartBodyguardAsync(Account account, Character character, int initialLevel)
    {
        this.LastSyncedLevel = Math.Clamp(initialLevel, 1, 400);
        if (!await this.InitializeInMemoryAsync(account, character, startIntelligence: false).ConfigureAwait(false))
        {
            return false;
        }

        this.StartIntelligence();
        return true;
    }

    /// <inheritdoc />
    public override async ValueTask StopAsync()
    {
        await this.StopControllerAsync().ConfigureAwait(false);
        await base.StopAsync().ConfigureAwait(false);
    }

    /// <inheritdoc />
    protected override void StartIntelligence()
    {
        base.StartIntelligence();
        this._controller = new VeyloraBodyguardController(this);
        this._controller.Start();
    }

    /// <inheritdoc />
    protected override async ValueTask InternalDisconnectAsync()
    {
        await this.StopControllerAsync().ConfigureAwait(false);
        await base.InternalDisconnectAsync().ConfigureAwait(false);
    }

    private async ValueTask StopControllerAsync()
    {
        if (this._controller is { } controller)
        {
            this._controller = null;
            try
            {
                await controller.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                this.Logger.LogDebug(ex, "Error stopping bodyguard controller for {Name}.", this.Name);
            }
        }
    }

    private sealed class BodyguardMuHelperSettings : IMuHelperSettings
    {
        private readonly string _classCode;
        private readonly VeyloraBodyguardConfiguration _config;

        public BodyguardMuHelperSettings(string classCode, VeyloraBodyguardConfiguration config)
        {
            this._classCode = classCode;
            this._config = config;
        }

        public int BasicSkillId => 0;
        public int ActivationSkill1Id => 0;
        public int ActivationSkill2Id => 0;
        public int DelayMinSkill1 => 0;
        public int DelayMinSkill2 => 0;
        public bool Skill1UseTimer => false;
        public bool Skill1UseCondition => false;
        public bool Skill1ConditionAttacking => false;
        public int Skill1SubCondition => 0;
        public bool Skill2UseTimer => false;
        public bool Skill2UseCondition => false;
        public bool Skill2ConditionAttacking => false;
        public int Skill2SubCondition => 0;
        public bool UseCombo => false;
        public int HuntingRange => 6;
        public int MaxSecondsAway => 15;
        public bool LongRangeCounterAttack => false;
        public bool ReturnToOriginalPosition => false;
        public int BuffSkill0Id => 0;
        public int BuffSkill1Id => 0;
        public int BuffSkill2Id => 0;
        public bool BuffOnDuration => this._classCode is "ELF" or "SUM";
        public bool BuffDurationForParty => this._classCode is "ELF";
        public int BuffCastIntervalSeconds => this._classCode is "ELF" or "SUM" ? 20 : 0;
        public bool AutoHeal => this._classCode is "ELF";
        public int HealThresholdPercent => this._config.ElfHealThresholdPercent;
        public bool UseDrainLife => this._classCode is "SUM";
        public bool UseHealPotion => true;
        public int PotionThresholdPercent => 60;
        public bool SupportParty => this._classCode is "ELF";
        public bool AutoHealParty => this._classCode is "ELF";
        public int HealPartyThresholdPercent => this._config.ElfHealThresholdPercent;
        public bool UseDarkRaven => false;
        public int DarkRavenMode => 0;
        public int ObtainRange => 0;
        public bool PickAllItems => false;
        public bool PickSelectItems => false;
        public bool PickJewel => false;
        public bool PickZen => false;
        public bool PickAncient => false;
        public bool PickExcellent => false;
        public bool PickExtraItems => false;
        public int PickSocketMinimum => 0;
        public IReadOnlyList<string> ExtraItemNames => Array.Empty<string>();
        public bool RepairItem => false;
        public bool UseSelfDefense => false;
        public bool AutoAcceptFriend => false;
        public bool AutoAcceptGuild => false;
        public bool AutoAcceptAnyone => false;
        public bool FallbackBasicAttack => true;
        public bool AutoSelectBestSkill => true;
        public bool AutoSelectBuffs => this._classCode is "ELF" or "SUM";
        public bool UseManaPotion => true;
        public bool OnlyHuntSafeMonsters => false;
        public bool PickUpgradeItems => false;
    }
}
