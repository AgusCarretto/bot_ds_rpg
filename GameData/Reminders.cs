using BotDsRpg.Models;

namespace BotDsRpg.GameData;

// Los recordatorios de cooldown (v0.16.0): cuando termina la espera de algo, el bot te avisa en el canal donde lo usaste. Todo lo que se lee y las cuentas de CUÁNDO es puro y vive acá;
// el guardado está en Repositories/ReminderRepository.cs, el reloj en Services/ReminderScheduler.cs y la pantalla de ajustes en Modules/ReminderModule.cs.
//
// Un recordatorio es una fila (jugador, tipo, canal, cuándo): el tipo es la misma clave que usa el cooldown de la base ("hunt", "travel", "chop", "mine", "boss", "buybox", "chop_adv",
// "mine_adv", y "vote" desde la v0.18.0) más tres que no viven en la tabla de cooldowns: "pet" (la comida de las mascotas, una hora por mascota), "daily" (la recompensa diaria, 24 horas) y "dragon" (el descanso de la cría del dragón, 12 horas, v0.33.0).
// AutoDelete: los avisos de esperas CORTAS (cacería, talar, minar) se borran solos a los pocos minutos para no ensuciar el canal; los de esperas largas se quedan.
public sealed record ReminderKind(string Key, string Emoji, string Name, string Command, string ReadyText, TimeSpan? AutoDelete);

// Una fila para guardar: de qué se trata y cuándo.
public sealed record ReminderDue(string Kind, DateTime DueUtc);

public static class ReminderCatalog
{
    // Lo que se borra solo (esperas cortas) a los 2 minutos.
    public static readonly TimeSpan ShortLived = TimeSpan.FromMinutes(2);

    public static readonly IReadOnlyList<ReminderKind> All =
    [
        // Los textos van con Loc.Mark (GameData/Loc.cs): son una tabla que se arma una sola vez, así que se traducen al MOSTRARLOS (Compose, con Loc.Tr), no acá.
        new("hunt", "🏹", Loc.Mark("Cacería"), "/hunt", Loc.Mark("¡Cacería lista! Ya podés volver a cazar con `/hunt`."), ShortLived),
        new("travel", "🗺️", Loc.Mark("Viaje"), "/travel", Loc.Mark("¡Viaje listo! Ya podés salir de expedición con `/travel`."), null),
        new("aventura", "🗺️", Loc.Mark("Aventura"), "/aventura", Loc.Mark("¡Tu próxima aventura está lista! Salí con `/aventura`."), null),
        new("chop", "🪓", Loc.Mark("Talar"), "/chop", Loc.Mark("¡Ya podés talar de nuevo con `/chop`!"), ShortLived),
        new("mine", "⛏️", Loc.Mark("Minar"), "/mine", Loc.Mark("¡Ya podés minar de nuevo con `/mine`!"), ShortLived),
        new("boss", "👑", Loc.Mark("Jefe"), "/boss", Loc.Mark("¡Jefe listo! Ya podés enfrentarlo con `/boss`, solo o con amigos (`/boss companero:@amigo`)."), null),
        new("buybox", "📦", Loc.Mark("Comprar caja"), "/taberna", Loc.Mark("¡Ya podés comprar otra caja! Pasá por la `/taberna`."), null),
        new("chop_adv", "🪓", Loc.Mark("Tala avanzada"), "/chop", Loc.Mark("¡La tala avanzada está lista! `/chop modo:Avanzada`."), null),
        new("mine_adv", "⛏️", Loc.Mark("Minería avanzada"), "/mine", Loc.Mark("¡La minería avanzada está lista! `/mine modo:Avanzada`."), null),
        new("fish", "🎣", Loc.Mark("Pescar"), "/fish", Loc.Mark("¡Ya podés pescar de nuevo con `/fish`!"), ShortLived),
        new("fish_adv", "🎣", Loc.Mark("Pesca avanzada"), "/fish", Loc.Mark("¡La pesca avanzada está lista! `/fish modo:Avanzada`."), null),
        new("pet", "🐾", Loc.Mark("Mascotas"), "/pet feed", Loc.Mark("¡Tus mascotas ya pueden comer! Dales de comer con `/pet feed`."), null),
        new("daily", "🎁", Loc.Mark("Diario"), "/daily", Loc.Mark("¡Tu recompensa diaria está lista! Reclamala con `/daily`."), null),
        new("vote", "🗳️", Loc.Mark("Votar"), "/vote", Loc.Mark("¡Ya podés votar de nuevo! Votá en top.gg y cobrá con `/vote`: un Baúl de Roble y el jefe reseteado."), null),
        new("dragon", "🐲", Loc.Mark("Dragón"), "/dragon-breed", Loc.Mark("¡Tu dragón puede criar de nuevo! Criá con `/dragon-breed` (con un amigo o solo)."), null),
        new("expedition", "🧭", Loc.Mark("Expedición"), "/pet expedition", Loc.Mark("¡Tu mascota volvió de la expedición! Recogé el premio con `/pet expedition`."), null),
        // Navidad (v0.66.0): solo del 1 al 24 de diciembre. El Krampus vive en la tabla de cooldowns ("krampus", 4 h); el calendario se avisa a la medianoche de Uruguay, cuando se abre el día siguiente.
        new(KrampusRules.CommandName, KrampusRules.Emoji, Loc.Mark("Krampus"), "/krampus", Loc.Mark("¡El Krampus volvió! Enfrentalo con `/krampus` y ganá Regalos."), null),
        new(AdventKey, "📅", Loc.Mark("Calendario de adviento"), "/navidad", Loc.Mark("¡Ya podés abrir el día nuevo del calendario de adviento! Abrilo con `/navidad` (o `aa adviento`)."), null),
    ];

    public const string AdventKey = "advent";

    public static ReminderKind? Find(string? key) => All.FirstOrDefault(k => k.Key == key);

    public static IReadOnlyList<string> Keys => All.Select(k => k.Key).ToList();

    // Las esperas que viven en la tabla de cooldowns, con su duración (la misma de CooldownCatalog, que es la que cobra cada comando).
    private static readonly IReadOnlyList<CooldownDefinition> StoredCooldowns =
        [.. CooldownCatalog.All, CooldownCatalog.ChopAdvanced, CooldownCatalog.MineAdvanced, CooldownCatalog.FishAdvanced, CooldownCatalog.Vote, KrampusRules.Cooldown];

    // De las filas de cooldown del jugador (comando, última vez) saca cuáles TODAVÍA corren y cuándo terminan. Lo que ya terminó no genera aviso (el jugador ya puede usarlo).
    // Un cooldown que se guardó con la espera "corta" de un jefe perdido ya viene acomodado en last_executed_at (ver CooldownCatalog.Boss), así que acá es siempre última vez + duración.
    // travelCooldown: la espera de /travel de ESE jugador (25 minutos con el Reno de Navidad); null = la de siempre.
    public static IReadOnlyList<ReminderDue> FromCooldowns(IEnumerable<(string Command, DateTime LastExecutedUtc)> rows, DateTime nowUtc, TimeSpan? travelCooldown = null)
    {
        var due = new List<ReminderDue>();
        foreach (var (command, last) in rows)
        {
            var definition = StoredCooldowns.FirstOrDefault(d => d.CommandName == command);
            if (definition is null || Find(command) is null)
            {
                continue;
            }

            var wait = definition == CooldownCatalog.Travel && travelCooldown is { } travel ? travel : definition.Duration;
            var ready = DateTime.SpecifyKind(last, DateTimeKind.Utc) + wait;
            if (ready > nowUtc)
            {
                due.Add(new ReminderDue(command, ready));
            }
        }

        return due;
    }

    // La espera de cada tipo (la misma que cobra el juego), para mostrarla en la pantalla de ajustes. null si la clave no existe.
    public static TimeSpan? WaitOf(string key) => key switch
    {
        "pet" => PetRules.FeedCooldown,
        "daily" => DailyRewardCalculator.MinInterval,
        "dragon" => DragonRules.BreedCooldown,
        "expedition" => null,   // depende de la duración que se elija (1, 4 u 8 horas): no hay una espera fija para mostrar
        AdventKey => null,      // no es una espera: el día nuevo se abre a la medianoche (ver WaitText)
        _ => StoredCooldowns.FirstOrDefault(d => d.CommandName == key)?.Duration,
    };

    // "1 min", "30 min", "5 h", "24 h" (las esperas del juego son enteras en minutos u horas).
    public static string WaitLabel(TimeSpan wait) =>
        wait.TotalHours >= 1 ? $"{(int)wait.TotalHours} h" : $"{Math.Max(1, (int)wait.TotalMinutes)} min";

    // La comida de las mascotas: cuando la PRIMERA mascota que todavía puede subir de nivel termine su espera. Si alguna ya puede comer ahora, o no hay mascotas que puedan subir, no hay aviso.
    // cooldown: la espera de ESE jugador (PlayerBonuses.PetFeedCooldown).
    public static ReminderDue? PetDue(IEnumerable<OwnedPet> pets, TimeSpan cooldown, DateTime nowUtc)
    {
        DateTime? earliest = null;
        foreach (var pet in pets.Where(p => !PetRules.IsMaxLevel(p)))
        {
            if (pet.LastFedAtUtc is not { } fed)
            {
                return null; // una que nunca comió ya puede comer: no hay nada que esperar
            }

            var ready = DateTime.SpecifyKind(fed, DateTimeKind.Utc) + cooldown;
            if (ready <= nowUtc)
            {
                return null; // ya hay una lista
            }

            earliest = earliest is null || ready < earliest ? ready : earliest;
        }

        return earliest is { } at ? new ReminderDue("pet", at) : null;
    }

    // La recompensa diaria: 24 horas después de la última vez que se reclamó.
    public static ReminderDue? DailyDue(DateTime? lastClaimUtc, DateTime nowUtc)
    {
        if (lastClaimUtc is not { } last)
        {
            return null;
        }

        var ready = DateTime.SpecifyKind(last, DateTimeKind.Utc) + DailyRewardCalculator.MinInterval;
        return ready > nowUtc ? new ReminderDue("daily", ready) : null;
    }

    // La cría del dragón (v0.33.0): cuando termine su descanso de 12 h. wait: lo que falta según el reloj de la base (PlayerDragon.Wait). Sin descanso, o con el dragón en el tier máximo (no hay nada que criar), no hay aviso.
    public static ReminderDue? DragonDue(TimeSpan wait, int tier, DateTime nowUtc) =>
        wait > TimeSpan.Zero && tier < DragonRules.MaxTier ? new ReminderDue("dragon", nowUtc + wait) : null;

    // La expedición de la mascota (v0.39.0): cuando termina, según el reloj de la base (ActiveExpedition.Remaining). Sin expedición, o si ya volvió, no hay aviso (ya se puede recoger).
    public static ReminderDue? ExpeditionDue(TimeSpan? remaining, DateTime nowUtc) =>
        remaining is { } wait && wait > TimeSpan.Zero ? new ReminderDue("expedition", nowUtc + wait) : null;

    // El calendario de adviento (v0.66.0): si ya abriste el día de hoy, el aviso sale a la medianoche de Uruguay (cuando se abre el siguiente). Sin día de hoy sin abrir no hay nada que esperar,
    // y abierto el 24 no hay siguiente.
    public static ReminderDue? AdventDue(ChristmasSettings settings, bool claimedToday, DateTime nowUtc)
    {
        if (!claimedToday || ChristmasRules.AdventDayAt(settings, nowUtc) == 0)
        {
            return null;
        }

        var next = UruguayCalendar.NextDayStartUtc(nowUtc);
        return ChristmasRules.AdventDayAt(settings, next) > 0 ? new ReminderDue(AdventKey, next) : null;
    }

    // El Krampus solo pelea del 1 al 24: un aviso que vencería después (o sin las fechas del evento) no se guarda. Los demás pasan siempre.
    public static bool InSeason(ReminderDue due, ChristmasSettings? christmas) =>
        due.Kind != KrampusRules.CommandName
        || (christmas is not null && ChristmasRules.PhaseAt(christmas, due.DueUtc) == ChristmasPhase.Farm);

    // Lo que dice la pantalla de ajustes al lado de cada aviso: «cada 5 h», «a la medianoche» (el calendario) o «cuando vuelve» (la expedición).
    public static string WaitText(string key) =>
        key == AdventKey ? Loc.T("a la medianoche")
        : WaitOf(key) is { } wait ? Loc.F($"cada {WaitLabel(wait)}")
        : Loc.T("cuando vuelve");

    // El mensaje de uno o varios avisos que vencieron juntos, para un jugador. Una sola cosa: una línea. Varias: un encabezado y una línea por cosa.
    public static string Compose(ulong discordId, IReadOnlyList<string> kinds)
    {
        var found = kinds.Select(Find).Where(k => k is not null).Select(k => k!).Distinct().ToList();
        if (found.Count == 0)
        {
            return string.Empty;
        }

        if (found.Count == 1)
        {
            return $"<@{discordId}> {found[0].Emoji} {Loc.Tr(found[0].ReadyText)}";
        }

        return $"<@{discordId}> " + Loc.T("⏰ ¡Ya podés de nuevo!") + "\n" + string.Join('\n', found.Select(k => $"{k.Emoji} **{Loc.Tr(k.Name)}** — `{k.Command}`"));
    }

    // Si TODOS los avisos del mensaje son de esperas cortas, el mensaje se borra solo; si hay uno largo, queda (el jugador lo necesita aunque vuelva tarde).
    public static TimeSpan? AutoDeleteFor(IReadOnlyList<string> kinds)
    {
        var found = kinds.Select(Find).Where(k => k is not null).Select(k => k!).ToList();
        return found.Count > 0 && found.All(k => k.AutoDelete is not null) ? found.Max(k => k.AutoDelete) : null;
    }

    // Esperas cortas: el aviso se omite si el jugador estaba jugando justo antes (ver Services/ReminderScheduler.cs): no tiene sentido avisarle a quien ya está pegándole al botón.
    public static bool IsShort(string kind) => Find(kind)?.AutoDelete is not null;

    // Un aviso que llega MUY tarde (el bot estuvo apagado) ya no sirve: una espera corta pasados 5 minutos, una larga pasadas 6 horas. Se descarta en lugar de mandar una ráfaga vieja al volver.
    public static bool IsStale(string kind, DateTime dueUtc, DateTime nowUtc) =>
        nowUtc - dueUtc > (IsShort(kind) ? TimeSpan.FromMinutes(5) : TimeSpan.FromHours(6));

    // Las claves de comando que, al ejecutarse, pueden haber cambiado el aviso de mascotas o el del diario (para no leer eso en cada comando).
    public static bool MayChangePet(string commandHint) => ContainsAny(commandHint, "pet", "mascota");

    public static bool MayChangeDaily(string commandHint) => ContainsAny(commandHint, "daily", "diario", "racha");

    // Criar (el slash /dragon-breed, los botones dragon_*, «aa dragon breed») cambia el descanso del dragón.
    public static bool MayChangeDragon(string commandHint) => ContainsAny(commandHint, "dragon", "dragón");

    // Mandar o recoger una expedición (el slash /pet expedition, los componentes pet_exp_* y «aa pet expedition») cambia el aviso de que la mascota volvió.
    public static bool MayChangeExpedition(string commandHint) => ContainsAny(commandHint, "expedition", "expedicion", "expedición", "pet_exp");

    // Abrir el día del calendario: el botón de /navidad (adv_claim:...) o «aa adviento|calendario|advent». Se mira la PRIMERA palabra para que «aa adventure» (la Aventura) no cuente.
    public static bool MayChangeAdvent(string commandHint)
    {
        string first = commandHint.TrimStart().Split(' ', 2)[0];
        return first.StartsWith("adv_claim", StringComparison.OrdinalIgnoreCase)
            || first.Equals("adviento", StringComparison.OrdinalIgnoreCase)
            || first.Equals("calendario", StringComparison.OrdinalIgnoreCase)
            || first.Equals("advent", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsAny(string text, params string[] needles) =>
        needles.Any(n => text.Contains(n, StringComparison.OrdinalIgnoreCase));
}

// La política de a quién se le mandan: hoy a todos (todavía no existe la membresía). Cuando exista, ESTE es el único lugar donde decidir quién recibe los avisos del bot.
public static class ReminderPolicy
{
    public static bool IsEligible(ulong discordId) => true;
}
