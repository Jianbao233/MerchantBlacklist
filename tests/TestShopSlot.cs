using Godot;
using MegaCrit.Sts2.Core.Entities.Merchant;

// Minimal wrapper for event dispatch; the entry and inventory are real game objects.
public partial class TestShopSlot : Node
{
    private sealed class Rug { public MerchantInventory Inventory { get; init; } }
    private readonly Rug _merchantRug;
    public MerchantEntry Entry { get; }
    public TestShopSlot(MerchantInventory inventory, MerchantEntry entry)
    { _merchantRug = new Rug { Inventory = inventory }; Entry = entry; }
}
