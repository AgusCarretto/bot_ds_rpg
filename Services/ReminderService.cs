using System.Collections.Concurrent;
using BotDsRpg.GameData;
using BotDsRpg.Repositories;

namespace BotDsRpg.Services;

// Arma la cola de recordatorios (GameData/Reminders.cs) a partir del estado REAL del jugador cada vez que termina un comando. No guarda nada propio en la base
// más que la cola (IReminderRepository): los cooldowns, la comida de las mascotas y el diario se vuelven a leer de donde ya viven, así que no hay un segundo reloj que
// se pueda desfasar del juego.
public interface IReminderService
{
    // Después de un comando (de barra, de botón o de texto) del jugador en ese canal. commandHint: el nombre del comando o el id del botón; sirve solo para decidir si hay que
    // volver a leer las mascotas o el diario (los cooldowns de la tabla se leen siempre). NUNCA tira: un recordatorio es un extra y no puede romper un comando.
    Task SyncAsync(ulong discordId, ulong channelId, string commandHint, CancellationToken cancellationToken = default);

    // Lo mismo para varios jugadores (los que participaron de una raid, que no tienen una interacción propia al terminar).
    Task SyncManyAsync(IEnumerable<ulong> discordIds, ulong channelId, string commandHint, CancellationToken cancellationToken = default);

    // La última vez que el bot vio al jugador usar algo (UTC); null si no lo vio desde que arrancó. El reloj lo usa para no avisarle una espera corta a quien ya está jugando.
    DateTime? LastActivityUtc(ulong discordId);
}

public sealed class ReminderService(
    IReminderRepository reminders,
    ICooldownRepository cooldowns,
    IUserRepository users,
    IPetRepository pets,
    IPlayerBonusService bonuses,
    IDragonRepository? dragons = null,
    IPetExpeditionRepository? expeditions = null,
    IChristmasService? christmas = null,
    IChristmasRepository? christmasRepository = null) : IReminderService
{
    private readonly ConcurrentDictionary<ulong, DateTime> _lastActivity = new();

    public DateTime? LastActivityUtc(ulong discordId) => _lastActivity.TryGetValue(discordId, out var at) ? at : null;

    public async Task SyncManyAsync(IEnumerable<ulong> discordIds, ulong channelId, string commandHint, CancellationToken cancellationToken = default)
    {
        foreach (ulong id in discordIds.Distinct())
        {
            await SyncAsync(id, channelId, commandHint, cancellationToken);
        }
    }

    public async Task SyncAsync(ulong discordId, ulong channelId, string commandHint, CancellationToken cancellationToken = default)
    {
        try
        {
            _lastActivity[discordId] = DateTime.UtcNow;
            if (!ReminderPolicy.IsEligible(discordId) || channelId == 0)
            {
                return;
            }

            var now = DateTime.UtcNow;
            var rows = await cooldowns.GetAllAsync(discordId, cancellationToken);
            // El Reno de Navidad (v0.57.0) acorta /travel a 25 minutos: solo se mira si hay un viaje esperando (si no, no hace falta leer los bonus).
            TimeSpan? travelCooldown = null;
            if (rows.Any(r => r.Command == CooldownCatalog.Travel.CommandName && DateTime.SpecifyKind(r.LastExecutedUtc, DateTimeKind.Utc) + CooldownCatalog.Travel.Duration > now)
                && await users.GetByDiscordIdAsync(discordId, cancellationToken) is { } traveler)
            {
                travelCooldown = (await bonuses.GetAsync(discordId, traveler.FuegoNuevo, cancellationToken)).TravelCooldown;
            }

            // El Krampus (v0.66.0) solo pelea del 1 al 24: un aviso que vencería fuera de esas fechas se descarta.
            var christmasSettings = christmas?.Settings;
            var candidates = new List<ReminderDue>(ReminderCatalog.FromCooldowns(rows.Select(r => (r.Command, r.LastExecutedUtc)), now, travelCooldown)
                .Where(d => ReminderCatalog.InSeason(d, christmasSettings)));

            // El calendario de adviento (v0.66.0) vive en event_advent_claims: solo se lee al abrir un día.
            if (ReminderCatalog.MayChangeAdvent(commandHint) && christmasSettings is not null && christmasRepository is not null)
            {
                int today = ChristmasRules.AdventDayAt(christmasSettings, now);
                bool claimedToday = today > 0 && (await christmasRepository.GetClaimedDaysAsync(discordId, christmasSettings.Season, cancellationToken)).Contains(today);
                if (ReminderCatalog.AdventDue(christmasSettings, claimedToday, now) is { } adventDue)
                {
                    candidates.Add(adventDue);
                }
            }

            bool pet = ReminderCatalog.MayChangePet(commandHint);
            bool daily = ReminderCatalog.MayChangeDaily(commandHint);
            bool dragon = ReminderCatalog.MayChangeDragon(commandHint);
            bool expedition = ReminderCatalog.MayChangeExpedition(commandHint);
            if (pet || daily)
            {
                var user = await users.GetByDiscordIdAsync(discordId, cancellationToken);
                if (user is not null)
                {
                    if (pet)
                    {
                        var playerBonuses = await bonuses.GetAsync(discordId, user.FuegoNuevo, cancellationToken);
                        var owned = await pets.GetOwnedAsync(discordId, cancellationToken);
                        if (ReminderCatalog.PetDue(owned, playerBonuses.PetFeedCooldown, now) is { } petDue)
                        {
                            candidates.Add(petDue);
                        }
                    }

                    if (daily && ReminderCatalog.DailyDue(user.LastDailyClaim, now) is { } dailyDue)
                    {
                        candidates.Add(dailyDue);
                    }
                }
            }

            // La cría del dragón (v0.33.0) tampoco vive en cooldowns: el descanso sale de player_dragons, con el reloj de la base.
            if (dragon && dragons is not null && await dragons.GetAsync(discordId, cancellationToken) is { } dragonOwned
                && ReminderCatalog.DragonDue(dragonOwned.Wait, dragonOwned.Tier, now) is { } dragonDue)
            {
                candidates.Add(dragonDue);
            }

            // La expedición de la mascota (v0.39.0) vive en pet_expeditions, con el reloj de la base.
            if (expedition && expeditions is not null && ReminderCatalog.ExpeditionDue((await expeditions.GetAsync(discordId, cancellationToken))?.Remaining, now) is { } expeditionDue)
            {
                candidates.Add(expeditionDue);
            }

            if (candidates.Count > 0)
            {
                await reminders.SyncAsync(discordId, channelId, candidates, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            BotLog.Warn(ex); // sin recordatorio, el comando salió igual
        }
    }
}
