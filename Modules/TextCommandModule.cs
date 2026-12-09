using BotDsRpg.GameData;
using BotDsRpg.Repositories;
using BotDsRpg.Services;
using Discord;
using Discord.Commands;
using Discord.WebSocket;

// Puente de comandos de texto tradicionales (prefijo "aa ", ver Program.cs) para quienes no
// puedan usar cómodamente el selector de slash commands (ej. desde el celular). Ninguno de estos
// métodos reimplementa lógica de negocio: todos llaman a los mismos repositorios/servicios que
// sus equivalentes en slash command, y reutilizan los mismos builders de Embed (públicos en sus
// módulos de origen) para que la respuesta se vea idéntica sea cual sea el camino usado.
//
// partial: dividido por dominio para que no siga creciendo como un único archivo de 450+ líneas
// cada vez que se suma un comando nuevo — ver TextCommandModule.Combat.cs, .Gathering.cs y
// .Economy.cs. El constructor primario (con todas las dependencias inyectadas) vive acá, y queda
// accesible desde las otras partes porque son la misma clase de C#.
public partial class TextCommandModule(
    IUserRepository userRepository,
    IItemRepository itemRepository,
    IInventoryRepository inventoryRepository,
    ICooldownRepository cooldownRepository,
    IGatheringRepository gatheringRepository,
    IShopRepository shopRepository,
    ICraftingRepository craftingRepository,
    IRecipeRepository recipeRepository,
    ICasinoRepository casinoRepository,
    ICasinoService casinoService,
    ICombatSessionService combatSessions,
    IAdventureCombatStarter combatStarter,
    IAdventureRepository adventureRepository,
    IProgressionRepository progressionRepository,
    IZoneRepository zoneRepository,
    IMonsterRepository monsterRepository,
    IRaidSessionService raidSessions,
    ITransferRepository transferRepository,
    IBoxRepository boxRepository,
    IBoxContextService boxContextService,
    IBankRepository bankRepository,
    IDustRepository dustRepository,
    IDropExchangeRepository dropExchangeRepository,
    IBuffRepository buffRepository,
    IMissionRepository missionRepository,
    IAchievementRepository achievementRepository,
    ITradeOfferService tradeOffers,
    IGameEventRepository gameEventRepository,
    IFarmAdvisor farmAdvisor,
    IDuelService duelService,
    IArenaService arenaService,
    IPetRepository petRepository,
    IPetExpeditionRepository petExpeditionRepository,
    IPlayerBonusService bonusService,
    IPlayerLanguageService languageService,
    IPlayerSettingsService settingsService,
    IZoneBoxService zoneBoxService,
    IBlessingRepository blessingRepository,
    IFuegoNuevoRepository fuegoNuevoRepository,
    IReminderRepository reminderRepository,
    IVoteRepository voteRepository,
    ITopGgVoteClient voteClient,
    IGameEvents gameEvents,
    IPartyBossService partyBoss,
    ITitleRepository titleRepository,
    IWorldBossService worldBossService,
    IBlackjackService blackjackService,
    IToolRepository toolRepository,
    IDragonRepository dragonRepository,
    IDragonBreedOfferService dragonOffers,
    IDragonBoardService dragonBoard,
    IAdminAccess adminAccess,
    IAdminRepository adminRepository,
    IRedeemCodeRepository redeemCodeRepository,
    IReferralRepository referralRepository,
    IDungeonService dungeonService,
    ICookingRepository cookingRepository,
    IRpsService rpsService,
    IRouletteBoardService rouletteBoards,
    IBestiaryRepository bestiaryRepository,
    IChristmasRepository christmasRepository,
    IChristmasService christmasService,
    ISnowmanService snowmanService,
    AdventureDeps adventureDeps) : ModuleBase<SocketCommandContext>
{
    // ---- Onboarding / clase ----

    // "aa start" — misma lógica que OnboardingModule.HandleStartAsync. Único comando de texto
    // que no exige estar registrado (ver Program.cs).
    [Command("start")]
    [Summary("Empezá tu aventura: elegí tu clase inicial.")]
    public async Task StartAsync()
    {
        try
        {
            var existing = await userRepository.GetByDiscordIdAsync(Context.User.Id);
            if (existing is not null)
            {
                await ReplyAsync(OnboardingModule.BuildAlreadyRegisteredMessage(existing));
                return;
            }

            await ReplyAsync(embed: OnboardingModule.BuildWelcomeEmbed(), components: OnboardingModule.BuildClassButtons());
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! No pude iniciar tu registro ahora mismo, intentá de nuevo en un momento."));
        }
    }

    // "aa class" / "aa c" — misma lógica que ClassModule.HandleClassCommandAsync.
    [Command("class")]
    [Alias("c")]
    [Summary("Elegí tu clase en Asado y Acero RPG.")]
    public async Task ClassAsync()
    {
        var player = await userRepository.GetByDiscordIdAsync(Context.User.Id);
        if (player is not null && !FuegoNuevoRules.CanChangeClass(player.Level, player.Xp))
        {
            await ReplyAsync(ClassModule.BuildLockedMessage(player));
            return;
        }

        await ReplyAsync(embed: ClassModule.BuildPromptEmbed(), components: ClassModule.BuildPromptButtons());
    }

    // ---- Ayuda ----

    // "aa tutorial" / "aa tu" — misma lógica que HelpModule.HandleTutorialAsync.
    [Command("tutorial")]
    [Alias("tu")]
    [Summary("Aprendé el loop básico del juego: recolección, herrería, combate y supervivencia.")]
    public Task TutorialAsync() => ReplyAsync(embed: HelpModule.BuildTutorialEmbed());

    // "aa info" / "aa in" — misma lógica que HelpModule.HandleInfoAsync.
    [Command("info")]
    [Alias("in")]
    [Summary("Mostrá la lista completa de comandos, agrupados por categoría (\"aa info enchant\" para ver los encantamientos).")]
    public Task InfoAsync([Remainder] string tema = "") => ReplyAsync(embed: HelpModule.BuildTopicEmbed(tema));

    // ---- Perfil ----

    // "aa profile" / "aa p" — misma lógica que GameModule.HandleProfileAsync, incluyendo poder
    // consultar a otro jugador mencionándolo: "aa p @alguien".
    [Command("profile")]
    [Alias("p")]
    [Summary("Mostrá tu estado actual, nivel y estadísticas (o los de otro jugador: \"aa p @alguien\").")]
    public async Task ProfileAsync([Remainder] IUser? targetUser = null)
    {
        IUser target = targetUser ?? Context.User;

        try
        {
            if (target.Id != Context.User.Id && await userRepository.GetByDiscordIdAsync(target.Id) is null)
            {
                await ReplyAsync(GameModule.BuildNotRegisteredMessage(GameModule.GetDisplayName(target)));
                return;
            }

            string avatarUrl = target.GetAvatarUrl() ?? target.GetDefaultAvatarUrl();
            var embed = await GameModule.BuildProfileEmbedAsync(
                userRepository, itemRepository, zoneRepository, buffRepository, target.Id, GameModule.GetDisplayName(target), avatarUrl, petRepository, bonusService, dragonRepository, settingsService);

            // Con banner (v0.50.0) el archivo viaja adjunto al mensaje; sin banner sale como siempre.
            if (ProfileBanners.AttachmentPathFor(embed) is { } bannerFile)
            {
                await Context.Channel.SendFileAsync(bannerFile, embed: embed);
            }
            else
            {
                await ReplyAsync(embed: embed);
            }
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! No pude acceder a ese perfil ahora mismo, intentá de nuevo en un momento."));
        }
    }

    // "aa inventory" / "aa i" — misma lógica que GameModule.HandleInventoryAsync, incluyendo poder
    // consultar a otro jugador mencionándolo: "aa i @alguien".
    [Command("inventory")]
    [Alias("i")]
    [Summary("Mostrá los materiales que tenés guardados (o los de otro jugador: \"aa i @alguien\").")]
    public async Task InventoryAsync([Remainder] IUser? targetUser = null)
    {
        IUser target = targetUser ?? Context.User;

        try
        {
            if (target.Id != Context.User.Id && await userRepository.GetByDiscordIdAsync(target.Id) is null)
            {
                await ReplyAsync(GameModule.BuildNotRegisteredMessage(GameModule.GetDisplayName(target)));
                return;
            }

            var view = await GameModule.BuildInventoryViewAsync(inventoryRepository, target.Id, GameModule.GetDisplayName(target), Context.User.Id, tab: null);
            await ReplyAsync(embed: view.Embed, components: view.Components);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("No pude consultar ese inventario ahora mismo, intentá de nuevo en un momento."));
        }
    }

    // "aa cd" — misma lógica que CooldownModule.HandleCooldownsAsync.
    [Command("cd")]
    [AcceptsReplyUser]
    [Summary("Mostrá el estado de tus cooldowns (\"aa cd @jugador\", o respondiendo su mensaje, los de otro); con \"aa cd orden cazar 1\", \"aa cd ocultar viajar\" o \"aa cd reset\" elegís qué líneas ver y en qué orden.")]
    public async Task CooldownsAsync(string action = "", [Remainder] string rest = "")
    {
        try
        {
            // Los cooldowns de OTRO jugador (v0.51.3): lo que se escribe después de «aa cd» no es una de las palabras de abajo, así que es a quién mirar (mención, ID o su nombre exacto; respondiendo su mensaje
            // la mención se pone sola, ver Services/ReplyUserInjection.cs).
            if (!string.IsNullOrWhiteSpace(action) && !CooldownModule.IsLayoutWord(action))
            {
                var target = Context.Guild is null ? null : await GuildUserTypeReader.ResolveAsync(Context.Guild, $"{action} {rest}".Trim());
                if (target is null)
                {
                    await ReplyAsync(Loc.T("No encontré a ese jugador ni entendí esa opción. Probá `aa cd @jugador`, `aa cd orden cazar 1`, `aa cd ocultar viajar` o `aa cd reset`."));
                    return;
                }

                // Mirarse a uno mismo («aa cd @yo») es el /cd de siempre.
                if (target.Id != Context.User.Id)
                {
                    var other = await CooldownModule.BuildOtherStatusAsync(cooldownRepository, userRepository, target, arenaService, bonusService, voteClient.Enabled, petRepository, dragonRepository, petExpeditionRepository, worldBossService,
                        (await settingsService.GetAsync(Context.User.Id)).CdLayout, christmasService, christmasRepository);
                    await ReplyAsync(other.Message, embed: other.Embed);
                    return;
                }

                action = string.Empty;
                rest = string.Empty;
            }

            // Lo que se escribe después de «aa cd» cambia qué líneas se ven y en qué orden (v0.51.0); sin nada solo se muestra el estado.
            string? note = await CooldownModule.ExecuteLayoutAsync(settingsService, Context.User.Id, action, rest);
            var embed = await CooldownModule.BuildStatusEmbedAsync(cooldownRepository, userRepository, Context.User.Id, arenaService, bonusService, voteClient.Enabled, petRepository, dragonRepository, petExpeditionRepository, worldBossService,
                (await settingsService.GetAsync(Context.User.Id)).CdLayout, christmasService: christmasService, christmasRepository: christmasRepository);
            await ReplyAsync(note, embed: embed);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("No pude consultar tus cooldowns ahora mismo, intentá de nuevo en un momento."));
        }
    }

    // "aa leaderboard [página]" / "aa lb 2" — misma lógica que LeaderboardModule.HandleLeaderboardAsync (5 páginas de 10).
    [Command("leaderboard")]
    [Alias("lb")]
    [Summary("Mostrá a los jugadores con más nivel/experiencia del server (aa lb 2 para la página 2, hasta la 5).")]
    public async Task LeaderboardAsync(int page = 1)
    {
        try
        {
            var (embed, components) = await LeaderboardModule.BuildLeaderboardAsync(userRepository, Context.User.Id, page);
            await ReplyAsync(embed: embed, components: components);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("No pude cargar el ranking ahora mismo, intentá de nuevo en un momento."));
        }
    }
}
