using BotDsRpg.GameData;
using Discord.Commands;
using BotDsRpg.Services;

// Cuarta parte de TextCommandModule (ver el comentario en TextCommandModule.cs): economía
// (tienda, forja, curación/consumibles, casino) y recompensas.
public partial class TextCommandModule
{
    // "aa daily" / "aa d" — misma lógica que DailyModule.HandleDailyAsync.
    [Command("daily")]
    [Alias("d")]
    [Summary("Reclamá tu recompensa diaria: más oro y EXP con la racha, y cajas desde el día 6.")]
    public async Task DailyAsync()
    {
        try
        {
            // Si es la primera vez que este usuario ejecuta un comando, se crea acá con los valores por defecto.
            var player = await userRepository.GetOrCreateUserAsync(Context.User.Id);

            int zoneRank = await MissionsModule.ResolveZoneRankAsync(zoneRepository, player.CurrentZoneId);
            var outcome = await progressionRepository.ClaimDailyAsync(Context.User.Id, zoneRank);
            var calculation = outcome.Calculation;

            if (calculation.Status == DailyClaimStatus.TooSoon)
            {
                await ReplyAsync(embed: DailyModule.BuildTooSoonEmbed(calculation));
                return;
            }

            // Antes solo /daily registraba el evento: con "aa daily" la misión "Reclamá tu /daily" y el logro Constante no avanzaban.
            await gameEvents.RecordVictoryAsync(Context.User.Id, GameEventKinds.DailyClaim, outcome.Result!);
            await gameEvents.RecordDailyStreakAsync(gameEventRepository, Context.User.Id, calculation.NewStreak);

            int gifts = await gameEvents.GrantEventGiftsAsync(Context.User.Id, GameEventKinds.DailyClaim, calculation.NewStreak);
            await ReplyAsync(embed: ChristmasDisplay.WithGifts(DailyModule.BuildResultEmbed(calculation, outcome.Result!, outcome.Receipt!), gifts));
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! No pude procesar tu recompensa diaria, intentá de nuevo en un momento."));
        }
    }

    // "aa shop view" / "aa sv" / "aa shop" a secas — misma lógica que ShopModule.HandleViewAsync
    // ("/shop view"). El alias "shop" sin nada más existe porque a diferencia de /shop (que en
    // Discord SIEMPRE obliga a elegir un subcomando antes de poder mandarlo), "aa shop" solo no
    // matchea ningún [Command] y devuelve "no reconozco ese comando" — con este alias, escribir
    // "aa shop" a secas ahora sí hace algo razonable (mostrar la tienda) en vez de nada.
    [Command("shop view")]
    [Alias("sv", "shop")]
    [Summary("Mostrá la tienda: comida y cajas en venta.")]
    public async Task ShopViewAsync()
    {
        try
        {
            await ReplyAsync(embed: ShopModule.BuildViewEmbed(
                await ShopModule.LoadShopItemsAsync(itemRepository), await buffRepository.GetItemBuffsAsync(),
                unlockedZoneRank: await boxContextService.MaxUnlockedRankAsync(Context.User.Id)));
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("No pude cargar la tienda ahora mismo, intentá de nuevo en un momento."));
        }
    }

    // "aa shop buy <item>" o "aa shop buy <cantidad> <item...>" (alias "aa sb") — misma lógica que /shop buy.
    [Command("shop buy")]
    [Alias("sb")]
    [Summary("Comprá un consumible de la tienda: \"aa shop buy <item>\" o \"aa shop buy <cantidad> <item>\".")]
    public Task ShopBuyAsync([Remainder] string item) => ShopBuyAsync(1, item);

    [Command("shop buy")]
    [Alias("sb")]
    public async Task ShopBuyAsync(int cantidad, [Remainder] string item)
    {
        try
        {
            var result = await ShopModule.ExecuteBuyAsync(userRepository, itemRepository, shopRepository, combatSessions, gameEvents, Context.User.Id, item, cantidad, boxContextService, dragonRepository);
            await ReplyAsync(result.PlainMessage, embed: result.Embed);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! No pude procesar la compra, intentá de nuevo en un momento."));
        }
    }

    // "aa shop sell <item>" o "aa shop sell <cantidad> <item...>" (alias "aa ss") — misma lógica que /shop sell.
    [Command("shop sell")]
    [Alias("ss")]
    [Summary("Vendé ítems de tu inventario: \"aa shop sell <item>\" o \"aa shop sell <cantidad> <item>\".")]
    public Task ShopSellAsync([Remainder] string item) => ShopSellAsync(1, item);

    [Command("shop sell")]
    [Alias("ss")]
    public async Task ShopSellAsync(int cantidad, [Remainder] string item)
    {
        try
        {
            var result = await ShopModule.ExecuteSellAsync(itemRepository, shopRepository, gameEvents, Context.User.Id, item, cantidad);
            await ReplyAsync(result.PlainMessage, embed: result.Embed);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! No pude procesar la venta, intentá de nuevo en un momento."));
        }
    }

    // "aa shop sellall" / "aa sa" — misma lógica que /shop sellall.
    [Command("shop sellall")]
    [Alias("sa")]
    [Summary("Vendé tu mochila y el equipo que llevás puesto a cambio de oro (te pregunta antes).")]
    public async Task ShopSellAllAsync()
    {
        try
        {
            // v0.53.0: pregunta antes de vender (ver ShopModule.BuildSellAllConfirmAsync); la venta la hace el botón «Sí».
            var result = await ShopModule.BuildSellAllConfirmAsync(shopRepository, Context.User.Id);
            await ReplyAsync(result.PlainMessage, embed: result.Embed, components: result.Components);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! No pude procesar la venta, intentá de nuevo en un momento."));
        }
    }

    // "aa forge recipes [zona]" / "aa fr [zona]" — el recetario que el jugador eligió en /config (v0.28.1): el CLÁSICO (por defecto) muestra la página de tu zona actual, o de la que digas, con lo que tenés de cada material;
    // el COMPLETO, todas las zonas juntas (una línea por receta), o solo la zona que digas (en /forge es el botón «Ver todas las recetas»).
    [Command("forge recipes")]
    [Alias("fr")]
    [Summary("Mostrá las recetas de forja de tu zona, o de otra: \"aa forge recipes [zona]\" (con \"aa config recetas completo\" salen todas las zonas juntas).")]
    public async Task ForgeRecipesAsync(int? zoneId = null)
    {
        try
        {
            // Si es la primera vez que este usuario ejecuta un comando, se crea acá con los valores por defecto.
            var player = await userRepository.GetOrCreateUserAsync(Context.User.Id);
            bool fullBook = (await settingsService.GetAsync(Context.User.Id)).FullRecipeBook;
            // Con la foto del herrero adjunta si es el archivo local (auditoría de UI, M15d), igual que `aa forge`.
            await NpcImages.SendAsync(Context.Channel, await ForgeModule.BuildRecipeBookForPlayerAsync(recipeRepository, zoneRepository, inventoryRepository, player, fullBook, zoneId));
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("No pude cargar las recetas ahora mismo, intentá de nuevo en un momento."));
        }
    }

    // "aa forge make <item>" / "aa fm <item>" — misma lógica que /forge make.
    [Command("forge make")]
    [Alias("fm")]
    [Summary("Pagale al herrero para forjar un ítem de las recetas conocidas.")]
    public async Task ForgeMakeAsync([Remainder] string item)
    {
        try
        {
            var result = await ForgeModule.ExecuteMakeAsync(userRepository, recipeRepository, craftingRepository, gameEvents, Context.User.Id, item, zoneRepository);
            await ReplyAsync(result.PlainMessage, embed: result.Embed, components: result.Components);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! Algo falló en la herrería, intentá de nuevo en un momento."));
        }
    }

    // "aa heal [comida]" / "aa he" — misma lógica que /heal: se cura toda la vida de una con lo necesario de la mochila. No funciona en combate.
    [Command("heal")]
    [Alias("he")]
    [Summary("Curate toda la vida de una comiendo lo necesario de tu mochila (o de la comida que elijas: \"aa heal Mate Amargo\"). No funciona en combate.")]
    public async Task HealAsync([Remainder] string? food = null)
    {
        try
        {
            var embed = await TavernModule.ExecuteHealAsync(userRepository, inventoryRepository, combatSessions, buffRepository, Context.User.Id, food, raidSessions, bonusService);
            await NpcImages.SendAsync(Context.Channel, embed);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! No pude procesar la curación, intentá de nuevo en un momento."));
        }
    }

    // "aa use <item>" / "aa u <item>" — misma lógica que /use. A diferencia de "aa heal", sí
    // funciona en combate (no gasta oro, solo un consumible del inventario).
    [Command("use")]
    [Alias("u")]
    [Summary("Usá un consumible de tu inventario para curar HP (funciona incluso en combate, sin gastar oro).")]
    public async Task UseAsync([Remainder] string item)
    {
        try
        {
            var result = await UseModule.ExecuteUseAsync(userRepository, itemRepository, inventoryRepository, combatSessions, buffRepository, Context.User.Id, item, raidSessions, gameEvents, bonusService);
            await ReplyAsync(result.PlainMessage, embed: result.Embed);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! No pude usar ese ítem, intentá de nuevo en un momento."));
        }
    }

    // "aa play <coinflip|slots|blackjack> <apuesta> [heads|tails]" / "aa pl ..." — misma lógica que /play.
    [Command("play")]
    [Alias("pl")]
    [Summary("Apostá tu oro: \"aa play coinflip <apuesta|all> <heads|tails>\", \"aa play slots <apuesta|all>\", \"aa play blackjack <apuesta|all>\", \"aa play ruleta <apuesta> [rojo|negro|par|impar|número]\" o \"aa play elementos @amigo <apuesta>\".")]
    public async Task PlayAsync(string game, string apuesta, string? lado = null)
    {
        // La ruleta (v0.55.0): «aa play ruleta 5k [rojo|17]», lo mismo que «aa ruleta» (ver TextCommandModule.Roulette.cs).
        if (game.Trim().ToLowerInvariant() is RouletteRules.GameKey or "roulette")
        {
            await RouletteAsync(apuesta, lado ?? string.Empty);
            return;
        }

        // Elementos (v0.54.0): contra otro jugador, con botones (ver TextCommandModule.Rps.cs).
        if (game.Trim().ToLowerInvariant() is RpsRules.GameKey or "elemento" or "elem")
        {
            await PlayElementsAsync(apuesta, lado);
            return;
        }

        try
        {
            // El blackjack es una mano con botones: ver Modules/BlackjackModule.cs ("aa bj" es el atajo).
            if (game.Trim().ToLowerInvariant() is "blackjack" or "bj" or "21")
            {
                var hand = await BlackjackModule.ExecuteStartAsync(blackjackService, Context.User.Id, apuesta);
                await ReplyAsync(hand.PlainMessage, embed: hand.Embed, components: hand.Components);
                return;
            }

            var result = await CasinoModule.ExecutePlayAsync(userRepository, casinoRepository, casinoService, Context.User.Id, game, apuesta, lado, gameEvents);
            await ReplyAsync(result.PlainMessage, embed: result.Embed);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await ReplyAsync(Loc.T("¡Upa! Algo falló en el casino, intentá de nuevo en un momento."));
        }
    }
}
