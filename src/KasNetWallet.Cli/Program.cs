using System.Text;
using System.Text.Json;
using KasNetWallet.Core;
using KasNetWallet.Core.Keystore;
using KasNetWallet.Core.Transfer;

namespace KasNetWallet.Cli;

internal static class Program
{
    const string PasswordVariable = WalletManager.PasswordEnvironmentVariable;

    static async Task<int> Main(string[] args)
    {
        try
        {
            var positionals = Positionals(args);
            if (positionals.Count == 0)
                return Fail("Use: status, balance, send, info, fees, generate-mnemonic, create, import, uri, sign, unlock, lock, anchor, tx.");
            var command = positionals[0];
            if (command == "generate-mnemonic")
            {
                Write(new { mnemonic = MnemonicService.Generate(24) });
                return 0;
            }

            var dir = WalletSettings.DefaultDirectory;
            var settings = WalletSettings.Load(Path.Combine(dir, "settings.json"));
            var network = Value(args, "--network") ?? Environment.GetEnvironmentVariable("KASNET_NETWORK");
            if (!string.IsNullOrWhiteSpace(network))
                settings.Network = ParseNetwork(network);
            var rpc = Value(args, "--rpc") ?? Environment.GetEnvironmentVariable("KASNET_RPC_URL");
            if (!string.IsNullOrWhiteSpace(rpc))
                settings.WrpcUrl = rpc;
            await using var wallet = new WalletManager(dir, settings);
            var net = NetworkName(settings.Network);

            switch (command)
            {
                case "status":
                    Write(new { network = net, address = wallet.Address, locked = !wallet.SessionOpen, keystore = wallet.KeystoreExists, session = wallet.SessionOpen });
                    return 0;
                case "unlock":
                    return Unlock(wallet, net);
                case "lock":
                    wallet.ClearSession();
                    Write(new { network = net, locked = true, session = false });
                    return 0;
                case "create":
                    return Create(wallet, net);
                case "import":
                    return Import(wallet, args, net);
                case "uri":
                    return Uri(wallet, positionals, net);
                case "sign":
                    return Sign(wallet, args, net);
                case "anchor":
                    await wallet.ConnectAsync();
                    return await Anchor(wallet, positionals, args, net);
                case "tx":
                    await wallet.ConnectAsync();
                    return await Tx(wallet, positionals, net);
                case "balance":
                    await wallet.ConnectAsync();
                    return await Balance(wallet, positionals, net);
                case "info":
                    await wallet.ConnectAsync();
                    return await Info(wallet, net);
                case "fees":
                    await wallet.ConnectAsync();
                    return await Fees(wallet, net);
                case "send":
                    await wallet.ConnectAsync();
                    return await Send(wallet, positionals, args, net);
                default:
                    return Fail("Unknown command " + command + ".");
            }
        }
        catch (TransferStatusUnknownException ex)
        {
            Write(new { error = ex.Message, errorCode = "SUBMISSION_UNKNOWN", txid = ex.TransactionId });
            return 1;
        }
        catch (Exception ex) when (IsExpected(ex))
        {
            return Fail(ex.Message, Code(ex), Hint(ex));
        }
    }

    static int Create(WalletManager wallet, string network)
    {
        if (wallet.KeystoreExists)
            return Fail("A wallet already exists for " + network + ".");
        var phrase = MnemonicService.Generate(24);
        wallet.CreateOrImport(phrase, Password());
        Write(new { network, address = wallet.Address, mnemonic = phrase });
        return 0;
    }

    static int Import(WalletManager wallet, string[] args, string network)
    {
        if (wallet.KeystoreExists)
            return Fail("A wallet already exists for " + network + ".");
        var path = Value(args, "--mnemonic-file");
        if (string.IsNullOrWhiteSpace(path))
            return Fail("import needs --mnemonic-file.");
        wallet.CreateOrImport(ReadText(path), Password());
        Write(new { network, address = wallet.Address, keystore = true });
        return 0;
    }

    static int Uri(WalletManager wallet, List<string> positionals, string network)
    {
        var address = positionals.Count >= 2 ? positionals[1] : wallet.Address;
        if (string.IsNullOrWhiteSpace(address))
            return Fail("No wallet address. Create or import a wallet, or pass an address.", "NO_CREDENTIALS");
        var amount = positionals.Count >= 3 ? positionals[2] : null;
        var message = positionals.Count >= 4 ? positionals[3] : null;
        Write(new { network, address, uri = PaymentLink.Format(address, amount, message) });
        return 0;
    }

    static int Unlock(WalletManager wallet, string network)
    {
        if (!wallet.KeystoreExists)
            return Fail("No wallet file for " + network + ".", "NO_CREDENTIALS");
        wallet.Unlock(Password());
        var until = wallet.SaveSession(UnlockSession.Lifetime);
        Write(new { network, address = wallet.Address, unlocked = true, session = true, until = until.ToUnixTimeSeconds() });
        return 0;
    }

    static void Open(WalletManager wallet) 
    {
        if (!wallet.TryResumeSession())
            wallet.Unlock(Password());
    }

    static int Sign(WalletManager wallet, string[] args, string network)
    {
        var message = args.Any(item => item == "--stdin")
            ? ReadStdin()
            : ReadMessageFile(args);
        if (message is null)
            return Fail("sign needs --message-file or --stdin.");
        if (!wallet.KeystoreExists)
            return Fail("No wallet file for " + network + ".", "NO_CREDENTIALS");
        Open(wallet);
        Write(new { network, address = wallet.Address, signature = wallet.SignPersonalMessage(message) });
        return 0;
    }

    static async Task<int> Anchor(WalletManager wallet, List<string> positionals, string[] args, string network)
    {
        if (positionals.Count < 2)
            return Fail("anchor needs the 64-character content hash.");
        if (!wallet.KeystoreExists)
            return Fail("No wallet file for " + network + ".", "NO_CREDENTIALS");
        Open(wallet);
        var payload = AnchorPayload.Text(positionals[1]);
        var amount = AnchorPayload.PaySompiFor(wallet.Settings.MassPolicyFor(wallet.Settings.Network), wallet.Settings.Network);
        TransferPlan plan;
        try
        {
            plan = await wallet.PreparePayloadAsync(wallet.Address!, amount, Encoding.UTF8.GetBytes(payload));
        }
        catch (ChangeBlockedException ex)
        {
            return Fail(ex.Message, "STORAGE_MASS_EXCEEDED", "Send max to your own address to consolidate, or lower the amount.", ex.SuggestedAmountSompi);
        }
        var accept = args.Any(item => item == "--accept-warnings");
        if (plan.Warnings.Count > 0 && !accept)
            return Fail(string.Join(" ", plan.Warnings), "FEE_WARNING", "Repeat the anchor with --accept-warnings only after the user accepts the warning.");
        var txid = await wallet.BroadcastAsync(plan, userConfirmed: true, warningsAcknowledged: accept || plan.Warnings.Count == 0);
        Write(new
        {
            status = "anchored",
            txid,
            payload,
            amount = KasText(plan.AmountSompi),
            fee = KasText(plan.FeeSompi),
            from = plan.From,
            to = plan.To,
            network
        });
        return 0;
    }

    static async Task<int> Tx(WalletManager wallet, List<string> positionals, string network)
    {
        if (positionals.Count < 2)
            return Fail("tx needs a transaction id.");
        var id = positionals[1].Trim().ToLowerInvariant();
        if (id.Length != 64 || id.Any(c => !System.Uri.IsHexDigit(c)))
            return Fail("Transaction id must be 64 hexadecimal characters.");
        var seen = await wallet.TransactionAsync(id);
        Write(new
        {
            txid = seen.TxId,
            found = seen.Found,
            confirmed = seen.Confirmed,
            confirmations = seen.Confirmations,
            payload = seen.Payload,
            from = seen.From,
            outputs = seen.Outputs,
            network
        });
        return 0;
    }

    static async Task<int> Balance(WalletManager wallet, List<string> positionals, string network)
    {
        var address = positionals.Count >= 2 ? positionals[1] : wallet.Address;
        if (string.IsNullOrWhiteSpace(address))
            return Fail("No wallet address. Create or import a wallet, or pass an address.", "NO_CREDENTIALS");
        var money = await wallet.BalanceOfAsync(address);
        Write(new { address, balance = KasText(money.Sompi), sompi = money.Sompi.ToString(), network });
        return 0;
    }

    static async Task<int> Info(WalletManager wallet, string network)
    {
        var status = await wallet.NodeStatusAsync();
        Write(new
        {
            network,
            url = wallet.Settings.EffectiveWrpcUrl,
            blocks = status.VirtualDaaScore,
            synced = status.IsSynced,
            version = status.ServerVersion
        });
        return 0;
    }

    static async Task<int> Fees(WalletManager wallet, string network)
    {
        var estimate = await wallet.FeeEstimateAsync();
        var low = estimate.LowBuckets.Count > 0 ? estimate.LowBuckets[^1] : null;
        var economic = estimate.NormalBuckets.Count > 0 ? estimate.NormalBuckets[0] : null;
        Write(new
        {
            network,
            low = Bucket(low?.Feerate, low?.EstimatedSeconds),
            economic = Bucket(economic?.Feerate, economic?.EstimatedSeconds),
            priority = Bucket(estimate.PriorityBucket?.Feerate, estimate.PriorityBucket?.EstimatedSeconds)
        });
        return 0;
    }

    static async Task<int> Send(WalletManager wallet, List<string> positionals, string[] args, string network)
    {
        if (positionals.Count < 3)
            return Fail("send needs an address and an amount, or max.");
        if (!wallet.KeystoreExists)
            return Fail("No wallet file for " + network + ".", "NO_CREDENTIALS");
        Open(wallet);
        var to = positionals[1];
        var amount = positionals[2];
        var priority = positionals.Count >= 4 && string.Equals(positionals[3], "priority", StringComparison.OrdinalIgnoreCase);
        double? rate = null;
        if (priority)
        {
            var bucket = (await wallet.FeeEstimateAsync()).PriorityBucket;
            if (bucket is null)
                return Fail("The node did not report a priority fee.", "RPC_TIMEOUT");
            rate = bucket.Feerate;
        }
        var max = string.Equals(amount, "max", StringComparison.OrdinalIgnoreCase);
        TransferPlan plan;
        try
        {
            plan = max
                ? await wallet.PrepareSendMaxAsync(to, FeeMode.NodeEstimate, feeRateSompiPerGram: rate)
                : await wallet.PrepareTransferAsync(to, Kas.ParseKas(amount), FeeMode.NodeEstimate, feeRateSompiPerGram: rate);
        }
        catch (ChangeBlockedException ex)
        {
            return Fail(ex.Message, "STORAGE_MASS_EXCEEDED", "Send max to your own address to consolidate, or lower the amount.", ex.SuggestedAmountSompi);
        }
        var accept = args.Any(item => item == "--accept-warnings");
        if (plan.Warnings.Count > 0 && !accept)
            return Fail(string.Join(" ", plan.Warnings), "FEE_WARNING", "Repeat the send with --accept-warnings only after the user accepts the warning.");
        var txid = await wallet.BroadcastAsync(plan, userConfirmed: true, warningsAcknowledged: accept || plan.Warnings.Count == 0);
        Write(new
        {
            status = "sent",
            txid,
            from = plan.From,
            to = plan.To,
            amount = KasText(plan.AmountSompi),
            fee = KasText(plan.FeeSompi),
            network
        });
        return 0;
    }

    static object? Bucket(double? feerate, double? estimatedSeconds) =>
        feerate is null ? null : new { feerate, estimatedSeconds };

    static string Password()
    {
        var password = Environment.GetEnvironmentVariable(PasswordVariable);
        if (string.IsNullOrEmpty(password))
            throw new ArgumentException("Set " + PasswordVariable + " for this process. The password is not accepted as an argument.");
        return password;
    }

    static string? ReadMessageFile(string[] args)
    {
        var path = Value(args, "--message-file");
        return string.IsNullOrWhiteSpace(path) ? null : ReadText(path);
    }

    static string ReadStdin()
    {
        using var input = Console.OpenStandardInput();
        using var copy = new MemoryStream();
        input.CopyTo(copy);
        var bytes = copy.ToArray();
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        if (bytes.Length == 0)
            throw new ArgumentException("sign stdin is empty.");
        return Encoding.UTF8.GetString(bytes);
    }

    static string ReadText(string path)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            bytes = bytes[3..];
        return Encoding.UTF8.GetString(bytes);
    }

    static WalletNetwork ParseNetwork(string text)
    {
        if (string.Equals(text, "mainnet", StringComparison.OrdinalIgnoreCase))
            return WalletNetwork.Mainnet;
        if (text.Equals("testnet10", StringComparison.OrdinalIgnoreCase) || text.Equals("testnet-10", StringComparison.OrdinalIgnoreCase))
            return WalletNetwork.Testnet10;
        throw new ArgumentException("Network must be mainnet or testnet-10.");
    }

    static string NetworkName(WalletNetwork network) => network == WalletNetwork.Mainnet ? "mainnet" : "testnet-10";

    static string KasText(ulong sompi)
    {
        var text = Kas.Format(sompi).TrimEnd('0').TrimEnd('.');
        return text.Length == 0 ? "0" : text;
    }

    static List<string> Positionals(string[] args)
    {
        var list = new List<string>();
        for (var i = 0; i < args.Length; i++)
        {
            var item = args[i];
            if (item is "--json" or "--accept-warnings")
                continue;
            if (item is "--stdin")
                continue;
            if (item is "--network" or "--message-file" or "--mnemonic-file" or "--rpc")
            {
                i++;
                continue;
            }
            list.Add(item);
        }
        return list;
    }

    static string? Value(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], name, StringComparison.Ordinal))
                return args[i + 1];
        }
        return null;
    }

    static bool IsExpected(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or FileNotFoundException or FormatException
            or TransferException or TransferStatusUnknownException
            or TimeoutException or OperationCanceledException or IOException or UnauthorizedAccessException
            or KasNetWallet.Core.Keystore.WrongPasswordException
            or KasNetWallet.Core.Keystore.UnlockThrottledException
            or KasNetWallet.Core.Keystore.KeystoreCorruptException
            or System.Net.WebSockets.WebSocketException;

    static string Code(Exception ex)
    {
        var message = ex.Message;
        if (ex is ChangeBlockedException || message.Contains("storage mass", StringComparison.OrdinalIgnoreCase) || message.Contains("mass limit", StringComparison.OrdinalIgnoreCase) || message.Contains("Amount too small", StringComparison.Ordinal))
            return "STORAGE_MASS_EXCEEDED";
        if (message.Contains("No spendable", StringComparison.Ordinal))
            return "NO_UTXOS";
        if (message.Contains("exceeds your balance", StringComparison.Ordinal) || message.Contains("too small to cover", StringComparison.Ordinal))
            return "INSUFFICIENT_FUNDS";
        if (ex is TimeoutException or OperationCanceledException || message.Contains("did not answer", StringComparison.Ordinal) || message.Contains("Connection failed", StringComparison.Ordinal))
            return "RPC_TIMEOUT";
        if (message.Contains(PasswordVariable, StringComparison.Ordinal) || message.Contains("No wallet", StringComparison.Ordinal))
            return "NO_CREDENTIALS";
        if (ex is TransferStatusUnknownException)
            return "SUBMISSION_UNKNOWN";
        return "WALLET_ERROR";
    }

    static string? Hint(Exception ex)
    {
        if (ex is ChangeBlockedException || Code(ex) == "STORAGE_MASS_EXCEEDED")
            return "Send max to your own address to consolidate, or lower the amount.";
        if (Code(ex) == "NO_UTXOS")
            return "Wait for confirmations or fund the wallet.";
        if (Code(ex) == "INSUFFICIENT_FUNDS")
            return "Check the balance, or send max.";
        if (Code(ex) == "RPC_TIMEOUT")
            return "Retry, or set KASNET_RPC_URL.";
        return null;
    }

    static void Write(object body) => Console.Out.WriteLine(JsonSerializer.Serialize(body));

    static int Fail(string message, string? code = null, string? hint = null, ulong? suggestedSompi = null)
    {
        Write(new
        {
            error = message,
            errorCode = code ?? "WALLET_ERROR",
            hint,
            suggestedSompi = suggestedSompi?.ToString()
        });
        return 1;
    }
}
