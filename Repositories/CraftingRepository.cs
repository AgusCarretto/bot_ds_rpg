using System.Data.Common;
using BotDsRpg.Data;
using BotDsRpg.GameData;
using BotDsRpg.Models;
using Dapper;

namespace BotDsRpg.Repositories;

public sealed class CraftingRepository(IDbConnectionFactory connectionFactory) : ICraftingRepository
{
    public async Task<CraftOutcome> CraftAsync(
        ulong discordId,
        int goldCost,
        IReadOnlyList<(int ItemId, string ItemName, int Quantity)> ingredients,
        int resultItemId,
        CancellationToken cancellationToken = default,
        bool sellEquipped = false,
        int? confirmedSellItemId = null)
    {
        using DbConnection connection = connectionFactory.CreateConnection();
        await connection.OpenAsync(cancellationToken);
        using DbTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);

        try
        {
            // FOR UPDATE: bloquea la fila del usuario hasta el commit, para que otra operación
            // concurrente (ej. /shop buy o /hunt en simultáneo) no pise esta validación.
            string selectUserSql = $"""
                SELECT {UserSql.SelectColumns}
                FROM users
                WHERE discord_id = @DiscordId
                FOR UPDATE;
                """;

            var user = await connection.QuerySingleAsync<User>(new CommandDefinition(
                selectUserSql, new { DiscordId = (long)discordId }, transaction: transaction, cancellationToken: cancellationToken));

            // Un arma o un amuleto se forja directo a equipamiento: si ese casillero ya está ocupado no se toca nada (hay que vender lo
            // equipado antes). La fila del jugador está bloqueada, así que esto no puede cambiar hasta el commit.
            string? resultType = await connection.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
                "SELECT type FROM items WHERE item_id = @ItemId;",
                new { ItemId = resultItemId }, transaction: transaction, cancellationToken: cancellationToken));
            bool isWeapon = resultType == "Weapon";
            bool isAmulet = resultType == "Amulet";
            string? toolKind = ToolRules.KindOfItemType(resultType);

            // Con sellEquipped (v0.67.0) la pieza puesta se vende acá mismo: su oro (refund) cuenta para pagar y se suma al cobrar. La misma pieza que se pide no se "reemplaza".
            int? equippedId = isWeapon ? user.WeaponId : isAmulet ? user.AmuletId : null;
            ReplacedGear? replaced = null;
            if (equippedId is int oldId)
            {
                if (!sellEquipped || oldId == resultItemId)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new CraftOutcome(
                        false, null, isWeapon ? "ya tenés un arma equipada: vendela primero." : "ya tenés un amuleto equipado: vendelo primero.", SlotOccupied: true);
                }

                var old = await connection.QuerySingleAsync<(string Name, string? Emoji, int SellPrice, int StatValue)>(new CommandDefinition(
                    "SELECT name, emoji, sell_price, stat_value FROM items WHERE item_id = @ItemId;",
                    new { ItemId = oldId }, transaction: transaction, cancellationToken: cancellationToken));
                int newStat = await connection.QuerySingleAsync<int>(new CommandDefinition(
                    "SELECT stat_value FROM items WHERE item_id = @ItemId;",
                    new { ItemId = resultItemId }, transaction: transaction, cancellationToken: cancellationToken));
                replaced = new ReplacedGear(oldId, old.Name, old.Emoji, Math.Max(0, old.SellPrice), isWeapon ? user.WeaponEnchant : user.AmuletEnchant, old.StatValue > newStat);

                // Venderla pierde algo (el encantamiento, o es mejor que la nueva): sin el «sí» del jugador para ESA pieza no se toca nada.
                if (replaced.Risky && confirmedSellItemId != oldId)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new CraftOutcome(false, null, null, SlotOccupied: true, Replaced: replaced, NeedsSellConfirm: true);
                }
            }

            int refund = replaced?.Refund ?? 0;

            // Una herramienta (v0.29.0) reemplaza a la que ya llevás de ese tipo, pero solo si es MEJOR: con una igual o mejor no se toca nada (ni materiales). Es el mismo candado de la fila del jugador que protege al arma.
            if (toolKind is not null)
            {
                int newMultiplier = await connection.QuerySingleAsync<int>(new CommandDefinition(
                    "SELECT stat_value FROM items WHERE item_id = @ItemId;",
                    new { ItemId = resultItemId }, transaction: transaction, cancellationToken: cancellationToken));
                int currentMultiplier = await connection.QuerySingleOrDefaultAsync<int>(new CommandDefinition(
                    "SELECT i.stat_value FROM player_tools t JOIN items i ON i.item_id = t.item_id WHERE t.discord_id = @DiscordId AND t.kind = @Kind;",
                    new { DiscordId = (long)discordId, Kind = toolKind }, transaction: transaction, cancellationToken: cancellationToken));

                if (currentMultiplier >= newMultiplier)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new CraftOutcome(false, null, "ya tenés una herramienta igual o mejor.", SlotOccupied: true);
                }
            }

            if ((long)user.Gold + refund < goldCost)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new CraftOutcome(false, null, $"te falta oro (necesitás {goldCost}, tenés {(long)user.Gold + refund}).", Replaced: replaced);
            }

            // El oro es INTEGER en la base: si lo de la venta lo pasaría del tope, no se forja nada (en vez de un error de la base).
            if ((long)user.Gold + refund - goldCost > int.MaxValue)
            {
                await transaction.RollbackAsync(cancellationToken);
                return new CraftOutcome(false, null, "tu oro pasaría el tope: gastá un poco antes.", Replaced: replaced);
            }

            const string selectQuantitySql = """
                SELECT quantity FROM inventory
                WHERE discord_id = @DiscordId AND item_id = @ItemId
                FOR UPDATE;
                """;

            foreach (var ingredient in ingredients)
            {
                int owned = await connection.QuerySingleOrDefaultAsync<int>(new CommandDefinition(
                    selectQuantitySql,
                    new { DiscordId = (long)discordId, ItemId = ingredient.ItemId },
                    transaction: transaction,
                    cancellationToken: cancellationToken));

                if (owned < ingredient.Quantity)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return new CraftOutcome(false, null, $"te falta **{ingredient.ItemName}** (necesitás {ingredient.Quantity}, tenés {owned}).", Replaced: replaced);
                }
            }

            // Ya validamos que alcanza con todo: descontamos oro (sumando lo de la pieza vendida) e ingredientes, sumamos el resultado.
            const string deductGoldSql = "UPDATE users SET gold = gold - @GoldCost + @Refund WHERE discord_id = @DiscordId;";
            await connection.ExecuteAsync(new CommandDefinition(
                deductGoldSql, new { DiscordId = (long)discordId, GoldCost = goldCost, Refund = refund }, transaction: transaction, cancellationToken: cancellationToken));

            const string deductIngredientSql = """
                UPDATE inventory SET quantity = quantity - @Quantity
                WHERE discord_id = @DiscordId AND item_id = @ItemId;
                """;

            foreach (var ingredient in ingredients)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    deductIngredientSql,
                    new { DiscordId = (long)discordId, ItemId = ingredient.ItemId, Quantity = ingredient.Quantity },
                    transaction: transaction,
                    cancellationToken: cancellationToken));
            }

            // Limpiamos las filas que quedaron en 0 para no acumular basura en el inventario.
            const string cleanupSql = "DELETE FROM inventory WHERE discord_id = @DiscordId AND quantity <= 0;";
            await connection.ExecuteAsync(new CommandDefinition(
                cleanupSql, new { DiscordId = (long)discordId }, transaction: transaction, cancellationToken: cancellationToken));

            if (isWeapon || isAmulet)
            {
                // weapon_id / amulet_id son nombres fijos (nunca input de usuario): seguro interpolarlos.
                // La pieza nueva arranca sin encantar (el encantamiento es de la pieza, GameData/Enchantments.cs).
                string equipSql = $"UPDATE users SET {(isWeapon ? "weapon_id" : "amulet_id")} = @ItemId, {(isWeapon ? "weapon_enchant" : "amulet_enchant")} = 0, {(isWeapon ? "weapon_enchant_kind" : "amulet_enchant_kind")} = {(isWeapon ? "'filo'" : "'guarda'")} WHERE discord_id = @DiscordId;";
                await connection.ExecuteAsync(new CommandDefinition(
                    equipSql, new { DiscordId = (long)discordId, ItemId = resultItemId }, transaction: transaction, cancellationToken: cancellationToken));
            }
            else if (toolKind is not null)
            {
                // La herramienta queda puesta (una por tipo; la nueva pisa a la vieja): no pasa por el inventario.
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO player_tools (discord_id, kind, item_id) VALUES (@DiscordId, @Kind, @ItemId)
                    ON CONFLICT (discord_id, kind) DO UPDATE SET item_id = EXCLUDED.item_id;
                    """,
                    new { DiscordId = (long)discordId, Kind = toolKind, ItemId = resultItemId }, transaction: transaction, cancellationToken: cancellationToken));
            }
            else
            {
                await InventoryUpsert.AddItemAsync(connection, transaction, discordId, resultItemId, 1, cancellationToken);
            }

            string selectUpdatedUserSql = $"SELECT {UserSql.SelectColumns} FROM users WHERE discord_id = @DiscordId;";
            var updated = await connection.QuerySingleAsync<User>(new CommandDefinition(
                selectUpdatedUserSql, new { DiscordId = (long)discordId }, transaction: transaction, cancellationToken: cancellationToken));

            await transaction.CommitAsync(cancellationToken);
            return new CraftOutcome(true, updated, null, isWeapon ? "weapon" : isAmulet ? "amulet" : toolKind is not null ? "tool" : null, Replaced: replaced);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }
}
