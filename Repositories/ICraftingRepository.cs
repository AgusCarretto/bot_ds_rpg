using BotDsRpg.Models;

namespace BotDsRpg.Repositories;

public interface ICraftingRepository
{
    // Valida y aplica una forja de forma atómica: descuenta oro, descuenta cada ingrediente
    // (elimina la fila de inventory si llega a 0) y entrega el resultado: un arma o un amuleto queda EQUIPADO directo (no pasa por el
    // inventario; si ese casillero ya estaba ocupado no se forja nada: SlotOccupied), cualquier otra cosa se suma al inventario. Si falta
    // oro o algún ingrediente no aplica ningún cambio y devuelve Success=false con el motivo en
    // FailureReason. Precondición: el usuario ya debe existir (llamar antes a
    // IUserRepository.GetOrCreateUserAsync).
    // sellEquipped (v0.67.0, el dueño: «si tenés para hacer pero tenés que vender, que al craftear te venda solo»): con el casillero ocupado por OTRA pieza, se vende
    // en la misma transacción (su oro cuenta para pagar la forja y el encantamiento se pierde, como al venderla en la taberna). Si venderla pierde algo
    // (ReplacedGear.Risky) no se toca nada y vuelve NeedsSellConfirm, salvo que confirmedSellItemId sea justo esa pieza (el jugador ya dijo que sí).
    Task<CraftOutcome> CraftAsync(
        ulong discordId,
        int goldCost,
        IReadOnlyList<(int ItemId, string ItemName, int Quantity)> ingredients,
        int resultItemId,
        CancellationToken cancellationToken = default,
        bool sellEquipped = false,
        int? confirmedSellItemId = null);
}
