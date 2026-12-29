using System.Text;
using HBHDeveloper;

Console.OutputEncoding = Encoding.UTF8;
var config = DeveloperConfig.Load(AppContext.BaseDirectory);
Directory.CreateDirectory(config.Root);
var log = new Log(config.Root);

switch (args.FirstOrDefault() ?? "run")
{
    case "set-key":
        Console.Write("HBHApp API key (not shown): ");
        var typed = new StringBuilder();
        while (Console.ReadKey(intercept: true) is var pressed && pressed.Key != ConsoleKey.Enter)
        {
            if (pressed.Key == ConsoleKey.Backspace) { if (typed.Length > 0) typed.Length--; }
            else if (!char.IsControl(pressed.KeyChar)) typed.Append(pressed.KeyChar);
        }
        Console.WriteLine();
        if (typed.ToString().Trim().Length < 10)
        {
            Console.WriteLine("That is too short for a key; nothing was saved.");
            return 1;
        }
        Secrets.SaveKey(config.Root, typed.ToString());
        Console.WriteLine("Saved, encrypted for your Windows account on this PC.");
        return 0;

    case "check":
        return await Checks.RunAsync(config, log, args.Contains("full")) ? 0 : 1;

    case "run":
        using (var single = new Mutex(true, @"Local\HBHDeveloper", out var first))
        {
            if (!first)
                return 0;  // The scheduled task looks every few minutes whether we still run.
            var key = Secrets.LoadKey(config.Root);
            if (key is null)
            {
                log.Error("There is no API key yet: HBHDeveloper set-key");
                return 1;
            }
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            using var hub = new HubClient(config, key, log);
            var store = new StateStore(config.Root);
            var workspace = new Workspace(config, log);
            var backend = ICodingBackend.Create(config);
            var guidelines = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "GUIDELINES.md"));
            var runner = new JobRunner(config, hub, backend, new Verifier(config, workspace, log), workspace, store, guidelines, log);
            log.Info($"HBH Developer starts ({config.Backend.Name}, {config.Hub.BaseUrl})");
            // On this thread: a mutex belongs to the thread that took it.
            new Service(config, hub, backend, runner, workspace, store, log).RunAsync(stop.Token).GetAwaiter().GetResult();
            log.Info("HBH Developer stopped");
            return 0;
        }

    default:
        Console.WriteLine("HBHDeveloper run | check [full] | set-key");
        return 1;
}
