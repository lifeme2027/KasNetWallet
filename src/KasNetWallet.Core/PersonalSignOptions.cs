namespace KasNetWallet.Core;

/// <summary>Options for <c>WalletManager.SignPersonalMessage(string, PersonalSignOptions)</c>.</summary>
public readonly struct PersonalSignOptions
{
    /// <summary>
    /// Kasware <c>noAuxRand</c>. True signs with 32 zero auxiliary bytes,
    /// which is rusty-kaspa <c>no_aux_rand</c> on secp256k1 0.29. False draws fresh bytes.
    /// </summary>
    public bool NoAuxRand { get; init; }
}
