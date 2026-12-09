namespace BotDsRpg.Models;

// Resultado de ICraftingRepository.CraftAsync: si falló, FailureReason explica qué faltó
// (oro o un ingrediente puntual) para poder mostrarlo directo en el embed de error.
// EquippedSlot: un arma o un amuleto forjado NO va al inventario, queda equipado ("weapon" / "amulet"). SlotOccupied: no se forjó porque
// ya tenía algo equipado en ese casillero (sin sellEquipped hay que venderlo primero).
// Replaced (v0.67.0): la pieza que estaba puesta en ese casillero. Con Success, se vendió en la misma forja (su oro ya está sumado); con NeedsSellConfirm, no se tocó nada
// porque venderla pierde algo (está encantada o es mejor que la nueva) y el jugador tiene que confirmarlo.
public sealed record CraftOutcome(
    bool Success, User? Player, string? FailureReason, string? EquippedSlot = null, bool SlotOccupied = false, ReplacedGear? Replaced = null, bool NeedsSellConfirm = false);

// La pieza que se vende al forjar otra en su casillero: nombre, emoji, lo que paga, su encantamiento y si suma MÁS que la nueva.
public sealed record ReplacedGear(int ItemId, string Name, string? Emoji, int Refund, int Enchant, bool Stronger)
{
    // Venderla pierde algo: el encantamiento (es de la pieza) o una pieza mejor que la que se forja.
    public bool Risky => Enchant > 0 || Stronger;
}
