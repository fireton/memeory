using System.Globalization;
using System.Text.Json;
using System.Runtime.InteropServices;

namespace MemeSearch;

public static class MvpCommand
{
    public static async Task<int> Run(string[] args)
    {
        try
        {
            if (args is ["import", ..]) return await Import(args[1..]);
            if (args is ["reindex", var target]) return await Reindex(target);
            if (args is not (["migrate"] or ["health"] or ["bot"])) return Usage();
            await using var store = new MvpStore(MvpOptions.Required("ConnectionStrings__Memeory"));
            if (args is ["migrate"]) await store.Migrate();
            if (args is ["health"]) await store.Check();
            if (args is ["bot"])
            {
                await store.Check();
                await RunBot(store);
            }
            return 0;
        }
        catch (TelegramError error)
        {
            Console.Error.WriteLine($"Telegram startup failed (API code {error.Code}). Check bot token, channel ID and membership.");
            return 1;
        }
        catch (Exception error)
        {
            var detail = error is InvalidOperationException && error.Message.StartsWith("Telegram error ", StringComparison.Ordinal)
                ? " " + error.Message : "";
            Console.Error.WriteLine($"MVP command failed ({error.GetType().Name}).{detail}");
            return 1;
        }
    }

    private static async Task RunBot(MvpStore store)
    {
        var owner = long.Parse(MvpOptions.Required("Telegram__AllowedUserId"), CultureInfo.InvariantCulture);
        var channels = MvpOptions.Channels;
        foreach (var channel in channels) Publication.ChannelNumber(channel);
        if (owner <= 0 || channels.Distinct().Count() != channels.Length) throw new ArgumentException();
        using var stop = new CancellationTokenSource();
        void Cancel(PosixSignalContext context) { context.Cancel = true; stop.Cancel(); }
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Cancel);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Cancel);
        using var telegram = new Telegram(MvpOptions.Required("Telegram__BotToken"));
        using var api = MvpOptions.Get("OpenAI__ApiKey") is null ? null : OpenAi.FromEnvironment(useDefaults: true);
        if (MvpOptions.Indexing && api is null) throw new InvalidOperationException("OpenAI__ApiKey");
        if (api is not null)
        {
            api.ReadDailySpend = store.Spend;
            api.SaveUsage = store.AddUsage;
        }
        try
        {
            Dictionary<long, string?> names = [];
            foreach (var id in channels)
                names[id] = (await telegram.Chat(id, stop.Token)).String("username");
            Console.WriteLine($"Telegram connected. Watching {names.Count} channel(s).");
            var bot = new Bot(store, telegram, owner, api, MvpOptions.Pipeline, MvpOptions.Staging,
                MvpOptions.Indexing, names, thresholds: MvpOptions.GetSearchThresholds());
            await bot.Run(stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    private static async Task<int> Import(string[] args)
    {
        string export;
        long id;
        string scope;
        var dry = args.LastOrDefault() == "--dry-run";
        if (args is [] or ["--dry-run"])
        {
            id = MvpOptions.Main;
            scope = "main";
            try { export = ExportImport.FindArchive(MvpOptions.ExportRoot); }
            catch (InvalidDataException error)
            {
                Console.Error.WriteLine(error.Message);
                return 2;
            }
        }
        else if (args is ["--export", _, "--channel-id", _, "--scope", _] or
            ["--export", _, "--channel-id", _, "--scope", _, "--dry-run"])
        {
            export = args[1];
            id = long.Parse(args[3], CultureInfo.InvariantCulture);
            scope = args[5];
        }
        else return Usage();

        if (scope is not ("main" or "buffer") || MvpOptions.Scope(id) != scope)
            throw new ArgumentException("The channel is not configured for this scope");
        await using var store = MvpOptions.Get("ConnectionStrings__Memeory") is { } dsn ? new MvpStore(dsn) : null;
        var stats = await ExportImport.Run(export, id, scope, MvpOptions.Staging, MvpOptions.Pipeline, store, dry);
        Console.WriteLine(JsonSerializer.Serialize(stats));
        if (dry)
        {
            Console.WriteLine(store is null ? "Existing jobs were not checked (no connection string)." : "Existing jobs checked.");
            if ((MvpOptions.Get("OpenAI__VisionModel") ?? "gpt-4.1") == "gpt-4.1")
                Console.WriteLine(FormattableString.Invariant(
                    $"Approximate cost based on pilot: USD {(stats.Eligible - stats.Known) * 0.00459m:F4}."));
        }
        return 0;
    }

    private static async Task<int> Reindex(string target)
    {
        Publication id;
        if (int.TryParse(target, NumberStyles.None, CultureInfo.InvariantCulture, out var message))
        {
            if (message == 0) return Usage();
            id = new(MvpOptions.Main, message);
        }
        else if (!target.StartsWith("https://t.me/c/", StringComparison.OrdinalIgnoreCase) ||
            !Publication.TryParse(target, MvpOptions.Channels.ToDictionary(channel => channel, _ => (string?)null), out id))
            return Usage();

        await using var store = new MvpStore(MvpOptions.Required("ConnectionStrings__Memeory"));
        var pipeline = MvpOptions.Pipeline;
        if (!await store.Reindex(id, pipeline))
        {
            var fingerprint = await store.ExportFingerprintForReindex(id);
            if (fingerprint is null)
            {
                Console.Error.WriteLine("No eligible post with that ID. Check the ID, channel and queue status.");
                return 1;
            }
            if (!await ExportImport.Reindex(id, fingerprint, MvpOptions.ExportRoot, MvpOptions.Staging, pipeline, store))
            {
                Console.Error.WriteLine("Could not queue the post. Check that the original image is in the channel export and the post is still eligible.");
                return 1;
            }
        }

        Console.WriteLine($"Post {id.Message} queued for reindexing.");
        return 0;
    }

    public static int Usage()
    {
        Console.WriteLine("Usage: demo | live --allow-paid-api | migrate | health | bot");
        Console.WriteLine("       import [--dry-run]");
        Console.WriteLine("       import --export FILE --channel-id ID --scope main|buffer [--dry-run]");
        Console.WriteLine("       reindex MESSAGE_ID | https://t.me/c/CHANNEL/MESSAGE_ID");
        return 2;
    }
}
