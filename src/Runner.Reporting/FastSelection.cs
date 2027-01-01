namespace Runner.Reporting;

public static partial class Reports
{
    // The caller supplies Git changes. Keep path matching specific to forge-1.20.
    private static IEnumerable<string> AffectedCases(string path)
    {
        path = path.Replace('\\', '/');
        while (path.StartsWith("./", StringComparison.Ordinal))
            path = path[2..];
        var parts = path.Split('/');
        var name = parts[^1].ToLowerInvariant();
        var dirs = parts[..^1].ToHashSet(StringComparer.Ordinal);
        if (dirs.Overlaps([".gradle", "run", "runs", "logs", "saves", "out", "build", ".local", "__pycache__"])
            || name.EndsWith(".md", StringComparison.Ordinal) || name is ".gitignore" or "license")
            return [];

        IEnumerable<string> All() => Catalogue.Select(c => c.Case);
        IEnumerable<string> Client() => Catalogue.Where(c => c.Layer == "L2").Select(c => c.Case);
        IEnumerable<string> Server() => Catalogue.Where(c => c.Layer != "L2").Select(c => c.Case);
        IEnumerable<string> Protocol() => ["world", "chat", "draft", "attachment", "multi", "cancel", "history", "rejoin", .. Server()];

        switch (path)
        {
            case "docs/ChatImage-Client-Cases.csv" or "tests/mc_smoke.py": return Client();
            case "docs/ChatImage-Server-Cases.csv" or "tests/multiplayer.py" or "tests/network_evidence.py"
                or "tests/v2_events.py": return Server();
            case "tests/frames.py" or "tests/fixtures.py": return ["media", "gif", "parse", "confirm", "layout", "settings", "reload", "recovery", "rejoin", .. Server()];
            case "tests/mc_cache.py": return ["attachment", "history"];
            case "tests/transfer.py": return Protocol();
            case "tests/catalog.json" or "version.txt" or "code_version.txt" or "init.sh" or "init.ps1"
                or "jdk_rules.sh" or "matrix.sh" or "matrix.ps1" or ".idea/ModAliasState.xml"
                or ".idea/ModMultiLoaders.xml" or ".github/workflows/test_forge.yml": return All();
        }
        if (path.StartsWith("tests/servers/", StringComparison.Ordinal))
            return Server();
        if (path.StartsWith("tests/clients/", StringComparison.Ordinal)
            || path.StartsWith("tests/drivers/forge-", StringComparison.Ordinal))
            return name switch
            {
                "chatimagenetwork.java" or "chatimagewire.java" => Server(),
                "chatimagefault.java" or "chatimagefaultserver.java" => ["R04", "R06", "R07"],
                "chatimagevisual.java" => ["parse", "confirm", "layout", "settings", "reload", "recovery", "rejoin"],
                _ when name.StartsWith("chatimageinput") || name == "chatimage-input.mixins.json"
                    => ["drop", "paste-text", "paste-image", "draft", "multi", "cancel"],
                "chatimagecachesmoke.java" => ["attachment", "history"],
                "chatimagesmoke.java" => Client(),
                _ => All()
            };
        if (path.StartsWith("tool/ModMultiVersionTool", StringComparison.Ordinal))
            return All();
        if (path.StartsWith("forge/forge-1.20/", StringComparison.Ordinal))
            return path["forge/forge-1.20/".Length..] is ".placeholder" or "support_version.txt"
                or "gradle/wrapper/gradle-wrapper.jar" or "gradle/wrapper/gradle-wrapper.properties" ? All() : [];
        if (parts[0] == "version-overlays" && parts.Length > 1)
        {
            if (parts[1].StartsWith("fabric-26.", StringComparison.Ordinal) || parts[1] == "neoforge-26.1")
                return [];
        }
        else if (parts[0] != "origin" && !path.StartsWith("forge/origin/", StringComparison.Ordinal))
            return [];

        if (dirs.Contains("resources"))
        {
            if (dirs.Contains("lang") && name.EndsWith(".json", StringComparison.Ordinal)) return ["boot", "chat"];
            if (name.EndsWith(".gif", StringComparison.Ordinal)) return ["media", "gif"];
            if (dirs.Contains("assets") || name == "logo.png") return ["boot"];
        }
        if (!name.EndsWith(".java", StringComparison.Ordinal)) return All();
        if (dirs.Overlaps(["network", "protocol", "transport"]) || name is "channelregistrationmixin.java"
            or "outgoingchatmixin.java" or "chatdraft.java" or "draftcontroller.java") return Protocol();
        if (dirs.Overlaps(["cache", "storage"]) || name.Contains("cache") || name.Contains("storage")
            || name is "textureupload.java" or "texturemanageraccessor.java" or "dynamictexture.java"
                or "nativeimagebackedtexture.java") return ["media", "gif", "attachment", "history", "recovery", "rejoin", .. Server()];
        if (name.Contains("gif")) return ["media", "gif"];
        if (dirs.Contains("preview") || name is "drawcontextmixin.java"
            or "guigraphicsmixin.java" or "previewclicks.java" or "chatimagestyle.java")
            return ["media", "gif", "parse", "confirm", "layout", "settings", "reload", "recovery", "rejoin"];
        if (dirs.Contains("paste") || name is "clipboardmixin.java" or "filedragmixin.java"
            or "editboxaccessor.java" or "commandsuggestionmixin.java" or "awthackmixin.java") return ["chat", "drop", "paste-text", "paste-image", "draft", "attachment", "multi", "cancel"];
        if (dirs.Contains("command")) return ["chat", "commands", "media", "attachment", "reload"];
        if (dirs.Contains("message") || name is "chatcomponentmixin.java" or "hovereventmixin.java")
            return ["chat", "commands", "media", "gif", "parse", "confirm", "layout", "attachment", .. Server()];
        if (dirs.Overlaps(["gui", "settings", "widget"]) || name == "keybindings.java") return ["boot", "chat", "media", "settings", "reload"];
        return All();
    }
}
