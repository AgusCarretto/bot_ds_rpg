using BotDsRpg.GameData;
using BotDsRpg.Models;
using BotDsRpg.Repositories;
using BotDsRpg.Services;
using Discord;
using Discord.Interactions;

// AttachmentPath: el archivo de la imagen del herrero que hay que adjuntar al mensaje (null si no hay imagen o es una URL).
public sealed record BlacksmithScene(Embed Embed, MessageComponent? Components, string? AttachmentPath = null);

// /forge (aa forge / aa herrero): hablás con el herrero en una escena en vez de tipear comandos. Aparece con su imagen
// (si hay una configurada, ver NpcImages) y te pregunta qué necesitás; elegís de la primera lista desplegable (✅ = ya tenés todo, ❌ = te falta
// algo, diciendo qué) y te contesta: forjado, o "andá a farmear". Su respuesta sale como un mensaje APARTE, justo debajo (si reemplazaba el
// texto de la escena se perdía), y la lista se vuelve a armar después de cada pedido, así podés seguir pidiendo. Por debajo es EXACTAMENTE la
// misma forja de "aa forge make" (ForgeModule.ExecuteMakeAsync): mismas validaciones, mismo cobro atómico y mismos eventos para misiones y logros.
//
// VER las recetas tiene DOS formas y cada jugador elige la suya en /config (PlayerSettings.FullRecipeBook; el clásico es el que viene por defecto, v0.28.1):
//  - CLÁSICO: la segunda lista elige una zona y la escena muestra las recetas de esa zona para tu clase (con lo que tenés de cada material ✅/❌), las de zonas que todavía no alcanzás con un 🔒.
//  - COMPLETO (v0.27.0): un botón abre el recetario con todas las zonas, una línea por receta, y desde ahí volvés al saludo.
// Las dos son solo para mirar: la primera lista sigue siendo la de tu zona.
public class BlacksmithModule(
    IUserRepository userRepository, IRecipeRepository recipeRepository, IZoneRepository zoneRepository,
    IInventoryRepository inventoryRepository, ICraftingRepository craftingRepository, IGameEvents gameEvents,
    IPlayerSettingsService settingsService)
    : InteractionModuleBase<SocketInteractionContext>
{
    private const string MenuPrefix = "blacksmith_pick";
    private const string ZonePrefix = "blacksmith_zone";
    private const string BookPrefix = "blacksmith_book";
    private const string HomePrefix = "blacksmith_home";

    [SlashCommand("forge", "Pasá por la herrería: elegí de la lista qué querés que te forje, o mirá las recetas de cada zona.")]
    public async Task HandleBlacksmithAsync()
    {
        await DeferAsync();

        try
        {
            var scene = await BuildSceneAsync(userRepository, recipeRepository, zoneRepository, inventoryRepository, Context.User.Id, fullBook: (await settingsService.GetAsync(Context.User.Id)).FullRecipeBook);
            if (scene.AttachmentPath is { } file)
            {
                await FollowupWithFileAsync(file, embed: scene.Embed, components: scene.Components);
            }
            else
            {
                await FollowupAsync(embed: scene.Embed, components: scene.Components);
            }
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await FollowupAsync(Loc.T("¡Upa! El herrero no está en la fragua ahora, intentá de nuevo en un momento."), ephemeral: true);
        }
    }

    // El id de cada desplegable lleva a quién pertenece la escena: otro jugador no puede pedirle cosas al herrero con la tuya.
    [ComponentInteraction($"{MenuPrefix}:*")]
    public async Task HandlePickAsync(string ownerRaw, string[] selected)
    {
        await DeferAsync();

        try
        {
            if (!ulong.TryParse(ownerRaw, out ulong ownerId) || ownerId != Context.User.Id)
            {
                await FollowupAsync(Loc.T("Esa charla es de otra persona: hablá con el herrero con **/forge**."), ephemeral: true);
                return;
            }

            var result = await ForgeModule.ExecuteMakeAsync(
                userRepository, recipeRepository, craftingRepository, gameEvents, Context.User.Id, selected.FirstOrDefault() ?? string.Empty, zoneRepository);

            // La escena se refresca (tus materiales y tu oro al día) y lo que contestó el herrero va en un mensaje aparte.
            var scene = await BuildSceneAsync(userRepository, recipeRepository, zoneRepository, inventoryRepository, Context.User.Id, fullBook: (await settingsService.GetAsync(Context.User.Id)).FullRecipeBook);

            await ModifyOriginalResponseAsync(p =>
            {
                p.Embed = scene.Embed;
                p.Components = scene.Components ?? new ComponentBuilder().Build();
            });

            await FollowupAsync(embed: BuildAnswerEmbed(result), components: result.Components);
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await FollowupAsync(Loc.T("¡Upa! No pude pasarle el pedido al herrero, intentá de nuevo en un momento."), ephemeral: true);
        }
    }

    // «Sí, vendé y forjá» (v0.67.0): el jugador aceptó vender su pieza encantada (o mejor que la nueva) para forjar la receta. Sirve igual desde /forge y desde «aa forge make».
    // El id lleva al dueño, el ítem que se forja y la pieza que aceptó vender: si mientras tanto tiene otra puesta, la forja vuelve a preguntar.
    [ComponentInteraction($"{ForgeModule.SellYesPrefix}:*:*:*")]
    public async Task HandleSellYesAsync(string ownerRaw, string resultRaw, string soldRaw)
    {
        await DeferAsync();

        try
        {
            if (!ulong.TryParse(ownerRaw, out ulong ownerId) || ownerId != Context.User.Id)
            {
                await FollowupAsync(Loc.T("Esa charla es de otra persona: hablá con el herrero con **/forge**."), ephemeral: true);
                return;
            }

            var recipe = int.TryParse(resultRaw, out int resultId) ? (await recipeRepository.GetAllAsync()).FirstOrDefault(r => r.ResultItem.ItemId == resultId) : null;
            if (recipe is null || !int.TryParse(soldRaw, out int soldId))
            {
                await FollowupAsync(Loc.T("No encontré esa receta, pedímela de nuevo en **/forge**."), ephemeral: true);
                return;
            }

            var result = await ForgeModule.ExecuteMakeAsync(
                userRepository, recipeRepository, craftingRepository, gameEvents, Context.User.Id, recipe.ResultItem.Name, zoneRepository, confirmedSellItemId: soldId);

            // La pregunta se reemplaza por la respuesta (sin botones, para no forjar dos veces con un doble click).
            await ModifyOriginalResponseAsync(p =>
            {
                p.Embed = BuildAnswerEmbed(result);
                p.Components = result.Components ?? new ComponentBuilder().Build();
            });
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await FollowupAsync(Loc.T("¡Upa! No pude pasarle el pedido al herrero, intentá de nuevo en un momento."), ephemeral: true);
        }
    }

    [ComponentInteraction($"{ForgeModule.SellNoPrefix}:*")]
    public async Task HandleSellNoAsync(string ownerRaw)
    {
        await DeferAsync();

        try
        {
            if (!ulong.TryParse(ownerRaw, out ulong ownerId) || ownerId != Context.User.Id)
            {
                await FollowupAsync(Loc.T("Esa charla es de otra persona: hablá con el herrero con **/forge**."), ephemeral: true);
                return;
            }

            await ModifyOriginalResponseAsync(p =>
            {
                p.Embed = new EmbedBuilder().WithColor(Color.Orange).WithDescription(Loc.T("⚒️ Listo, no toqué nada: seguís con lo que tenías puesto.")).Build();
                p.Components = new ComponentBuilder().Build();
            });
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await FollowupAsync(Loc.T("¡Upa! No pude pasarle el pedido al herrero, intentá de nuevo en un momento."), ephemeral: true);
        }
    }

    // CLÁSICO: elegiste una zona para ver sus recetas: la escena cambia a esa zona (y deja marcada la que elegiste).
    [ComponentInteraction($"{ZonePrefix}:*")]
    public async Task HandleZoneAsync(string ownerRaw, string[] selected)
    {
        await DeferAsync();

        try
        {
            if (!ulong.TryParse(ownerRaw, out ulong ownerId) || ownerId != Context.User.Id)
            {
                await FollowupAsync(Loc.T("Esa charla es de otra persona: hablá con el herrero con **/forge**."), ephemeral: true);
                return;
            }

            if (!int.TryParse(selected.FirstOrDefault(), out int zoneId))
            {
                await FollowupAsync(Loc.T("No entendí qué zona querías ver, probá de nuevo."), ephemeral: true);
                return;
            }

            var scene = await BuildSceneAsync(userRepository, recipeRepository, zoneRepository, inventoryRepository, Context.User.Id, viewZoneId: zoneId);

            await ModifyOriginalResponseAsync(p =>
            {
                p.Embed = scene.Embed;
                p.Components = scene.Components ?? new ComponentBuilder().Build();
            });
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await FollowupAsync(Loc.T("¡Upa! No pude abrir esa página de recetas, intentá de nuevo en un momento."), ephemeral: true);
        }
    }

    // COMPLETO: tocaste «Ver todas las recetas»: la escena muestra el recetario completo (todas las zonas, una línea por receta) en vez del saludo. Es solo para mirar.
    [ComponentInteraction($"{BookPrefix}:*")]
    public async Task HandleBookAsync(string ownerRaw) => await ShowSceneAsync(ownerRaw, showBook: true);

    // COMPLETO: tocaste «Volver a la herrería»: vuelve el saludo del herrero.
    [ComponentInteraction($"{HomePrefix}:*")]
    public async Task HandleHomeAsync(string ownerRaw) => await ShowSceneAsync(ownerRaw, showBook: false);

    // Estos dos botones solo existen en la escena del recetario completo, así que acá la escena siempre se arma en ese modo (aunque el jugador haya cambiado /config con un mensaje viejo a la vista).
    private async Task ShowSceneAsync(string ownerRaw, bool showBook)
    {
        await DeferAsync();

        try
        {
            if (!ulong.TryParse(ownerRaw, out ulong ownerId) || ownerId != Context.User.Id)
            {
                await FollowupAsync(Loc.T("Esa charla es de otra persona: hablá con el herrero con **/forge**."), ephemeral: true);
                return;
            }

            var scene = await BuildSceneAsync(userRepository, recipeRepository, zoneRepository, inventoryRepository, Context.User.Id, showBook, fullBook: true);

            await ModifyOriginalResponseAsync(p =>
            {
                p.Embed = scene.Embed;
                p.Components = scene.Components ?? new ComponentBuilder().Build();
            });
        }
        catch (Exception ex)
        {
            BotLog.Error(ex);
            await FollowupAsync(Loc.T("¡Upa! No pude abrir el recetario, intentá de nuevo en un momento."), ephemeral: true);
        }
    }

    // La respuesta del herrero a lo que pediste, como mensaje propio: el embed del resultado (forjado, o por qué no pudo), o el rechazo simple.
    public static Embed BuildAnswerEmbed(ForgeModule.ForgeMakeResult result) =>
        result.Embed
        ?? new EmbedBuilder().WithColor(Color.Orange)
            .WithDescription(string.IsNullOrWhiteSpace(result.PlainMessage) ? "⚒️" : result.PlainMessage)
            .Build();

    // La escena: el saludo del herrero (o las recetas) y los controles. Pública y sin Context para que "aa herrero" muestre exactamente lo mismo.
    //  - fullBook = false (el clásico, el de siempre): el saludo lleva la lista para forjar y el selector de zonas; con viewZoneId se muestra la página de esa zona.
    //  - fullBook = true (el completo): el saludo lleva la lista para forjar y el botón «Ver todas las recetas»; con showBook se muestra el recetario completo y el botón para volver.
    public static async Task<BlacksmithScene> BuildSceneAsync(
        IUserRepository userRepository, IRecipeRepository recipeRepository, IZoneRepository zoneRepository,
        IInventoryRepository inventoryRepository, ulong discordId, bool showBook = false, bool fullBook = false, int? viewZoneId = null)
    {
        var player = await userRepository.GetByDiscordIdAsync(discordId);
        if (player is null)
        {
            return new BlacksmithScene(
                new EmbedBuilder().WithTitle(Loc.T("⚒️ La Herrería")).WithColor(Color.Orange)
                    .WithDescription(Loc.T("Primero tenés que empezar tu aventura con **/start**.")).Build(),
                null);
        }

        var recipes = await recipeRepository.GetAllAsync();
        var zones = ZoneRanking.ForPlayer(await zoneRepository.GetAllAsync(), player.FuegoNuevo);
        var inventory = await inventoryRepository.GetByDiscordIdAsync(discordId);
        var owned = inventory.ToDictionary(entry => entry.ItemName, entry => entry.Quantity);
        var choices = ForgeChoices.MenuFor(recipes, zones, player, owned);

        // Las zonas con recetas, de la más fácil a la más difícil: lo que se puede mirar en el selector del recetario clásico.
        var zonesWithRecipes = ZoneRanking.OrderByDifficulty(zones)
            .Where(z => recipes.Any(r => r.ZoneId == z.ZoneId))
            .ToList();

        var image = NpcImages.Blacksmith;
        EmbedBuilder embed;

        if (!fullBook && viewZoneId is int zoneId)
        {
            // CLÁSICO: la página de recetas de la zona elegida (con lo que tenés de cada material). La frase de cómo forjar es la de la escena.
            embed = ForgeModule.RenderZonePageEmbed(
                    recipes, zones, player.Class, zoneId, owned, player.Gold, player.Level,
                    forgeHint: choices.Count > 0 ? Loc.T("Forjá desde la primera lista (✅ lo que ya podés hacer).") : Loc.T("Todavía no tenés nada para forjar en tu zona."),
                    highestZoneCleared: player.HighestZoneCleared)
                .ToEmbedBuilder()
                .WithColor(Color.Orange);
        }
        else if (fullBook && showBook)
        {
            // COMPLETO: el recetario con todas las zonas para tu clase, con 🔒 en las que todavía no alcanzás. La frase de cómo forjar es la de la escena.
            embed = ForgeModule.RenderRecipesEmbed(
                    recipes, zones, player.Class, null, player.Level,
                    forgeHint: choices.Count > 0 ? Loc.T("Forjá desde la lista de arriba (✅ lo que ya podés hacer).") : Loc.T("Todavía no tenés nada para forjar en tu zona."),
                    highestZoneCleared: player.HighestZoneCleared)
                .ToEmbedBuilder()
                .WithColor(Color.Orange);
        }
        else
        {
            string talk = choices.Count == 0
                ? NpcDialogue.Blacksmith(BlacksmithLine.NoRecipes)
                : Loc.F($"{NpcDialogue.Blacksmith(BlacksmithLine.Greeting, fuegoNuevo: player.FuegoNuevo)}\n\n_✅ podés · ❌ te falta_");

            if (fullBook)
            {
                talk += Loc.T("\n_📜 Con el botón de abajo ves todas las recetas._");
            }
            else if (zonesWithRecipes.Count > 0)
            {
                talk += Loc.T("\n_📜 En la segunda lista mirás las recetas de cada zona._");
            }

            embed = new EmbedBuilder().WithTitle(Loc.T("⚒️ La Herrería")).WithColor(Color.Orange).WithDescription(talk);
        }

        // La foto del herrero va de miniatura en toda la charla (el mensaje conserva el adjunto cuando se edita).
        if (image is not null)
        {
            embed.WithThumbnailUrl(image.Reference);
        }

        var components = new ComponentBuilder();
        int row = 0;

        if (choices.Count > 0)
        {
            var menu = new SelectMenuBuilder()
                .WithCustomId($"{MenuPrefix}:{discordId}")
                .WithPlaceholder(Loc.T("🔨 ¿Qué querés que te forje?"))
                .WithMinValues(1)
                .WithMaxValues(1);
            foreach (var choice in choices)
            {
                // El valor es el nombre del ítem que se forja: su emoji va en la opción (el ✅ / ❌ del estado se queda en el texto) y lo que falta, en el renglón gris de abajo.
                menu.AddItemOption(choice.Value, choice.Label, choice.Value, choice.Description);
            }

            components.WithSelectMenu(menu, row++);
        }

        if (fullBook)
        {
            // Un solo botón: abre el recetario completo, y desde el recetario vuelve al saludo.
            components.WithButton(
                showBook ? Loc.T("↩ Volver a la herrería") : Loc.T("📜 Ver todas las recetas"),
                showBook ? $"{HomePrefix}:{discordId}" : $"{BookPrefix}:{discordId}",
                ButtonStyle.Secondary, row: row);
        }
        else if (zonesWithRecipes.Count > 0)
        {
            components.WithSelectMenu(ZoneMenu(discordId, player, zonesWithRecipes, viewZoneId), row);
        }

        var built = embed.Build();
        return new BlacksmithScene(built, fullBook || row > 0 || zonesWithRecipes.Count > 0 ? components.Build() : null, NpcImages.AttachmentPathFor(built));
    }

    // Una opción por zona: "🌲 Zona 2 · Bosque de Cenizas" y, abajo, el nivel que pide (y si es la tuya). Sin emojis personalizados en las
    // opciones (si el bot no puede usar uno, Discord rechaza el mensaje ENTERO): los de las zonas son emojis comunes de texto.
    private static SelectMenuBuilder ZoneMenu(ulong discordId, User player, IReadOnlyList<Zone> zones, int? viewZoneId)
    {
        var menu = new SelectMenuBuilder()
            .WithCustomId($"{ZonePrefix}:{discordId}")
            .WithPlaceholder(Loc.T("📜 Ver las recetas de una zona"))
            .WithMinValues(1)
            .WithMaxValues(1);

        foreach (var zone in zones)
        {
            string label = Loc.F($"{zone.Emoji ?? "🗺️"} Zona {zone.ZoneId} · {zone.Name}");
            string description = Loc.F($"Nivel {zone.MinLevel}+") + (zone.ZoneId == player.CurrentZoneId ? Loc.T(" · tu zona") : string.Empty);
            menu.AddOption(
                label.Length <= 100 ? label : label[..99] + "…",
                zone.ZoneId.ToString(),
                description,
                isDefault: viewZoneId == zone.ZoneId);
        }

        return menu;
    }
}
