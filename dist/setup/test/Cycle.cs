using System;
using System.IO;
using SP2Chinese.Setup;

internal static class Cycle
{
    private static int Main(string[] args)
    {
        var manifest = Manifest.Load(args[1]);
        var installer = new Installer(Payload.OpenFromFile(args[0]), manifest, null, Console.WriteLine);
        var game = Path.Combine(Path.GetTempPath(), "sp2cycle-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(game);
        try
        {
            string plugin = Path.Combine(game, "BepInEx/plugins/SP2Chinese");
            string history = Path.Combine(game, "BepInEx/_mod_backups");
            for (int round = 1; round <= 5; round++)
            {
                Require(installer.Install(game));
                if (!File.Exists(Path.Combine(game, Installer.DllRel))) return 1;
                Require(installer.Uninstall(game));
                int count = Directory.GetDirectories(history, "SP2Chinese-uninstalled-*").Length;
                Console.WriteLine($"第 {round} 轮卸载后保留 {count} 份备份");
                if (Directory.Exists(plugin) || count != Math.Min(round, 3)) return 1;
            }
            for (int round = 0; round < 5; round++) Require(installer.Install(game));
            int installations = Installer.ListHistory(game).FindAll(b => b.Kind == "安装备份").Count;
            if (installations != 3 || Directory.GetDirectories(history, ".install-*").Length != 0) return 1;
            if (Payload.Sha256OfFile(Path.Combine(game, Installer.DictRel)) != manifest.DictSha256) return 1;
            Console.WriteLine("RESULT: cycle OK");
            return 0;
        }
        finally { Directory.Delete(game, true); }
    }

    private static void Require(Installer.Outcome outcome)
    {
        if (!outcome.Success) throw new IOException(outcome.Message);
    }
}
