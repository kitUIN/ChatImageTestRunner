#:property PublishAot=false
// Run from the runner root with a trusted installed Forge distribution.
// dotnet run --file tools/ServerLock.cs -- ../ChatImage
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

if (args.Length != 1) throw new ArgumentException("Expected the ChatImage checkout.");
var home = Path.Combine(args[0], "tests/.local/forge-dist/forge-1.20.1-47.4.32");
const string launch = "libraries/net/minecraftforge/forge/1.20.1-47.4.32/win_args.txt";
byte[] command = File.ReadAllBytes(Path.Combine(home, launch));
if (Convert.ToHexStringLower(SHA256.HashData(command)) != "0857f6e98ff1c7ebabab23522895f23480d3c8278efaba7eea98b89ff9377d5e")
    throw new InvalidDataException("Unexpected Forge server bootstrap configuration");

// Include only the official bootstrap classpath and runtime modules discovered by Forge.
var paths = Regex.Matches(System.Text.Encoding.ASCII.GetString(command), @"libraries/[\w./-]+\.jar")
    .Select(match => match.Value).ToHashSet(StringComparer.Ordinal);
paths.Add(launch);
paths.Add("libraries/net/minecraft/server/1.20.1-20230612.114412/server-1.20.1-20230612.114412-srg.jar");
paths.Add("libraries/net/minecraftforge/forge/1.20.1-47.4.32/forge-1.20.1-47.4.32-universal.jar");
paths.Add("libraries/net/minecraftforge/forge/1.20.1-47.4.32/forge-1.20.1-47.4.32-server.jar");
foreach (var name in new[] { "fmlcore", "javafmllanguage", "lowcodelanguage", "mclanguage" })
    paths.Add($"libraries/net/minecraftforge/{name}/1.20.1-47.4.32/{name}-1.20.1-47.4.32.jar");

var files = paths.Order(StringComparer.Ordinal).Select(relative =>
{
    using var input = File.OpenRead(Path.Combine(home, relative));
    return new { Path = "server/" + relative, Sha256 = Convert.ToHexStringLower(SHA256.HashData(input)), Size = input.Length };
}).ToArray();
var json = JsonSerializer.Serialize(files, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
File.WriteAllText("src/Runner.Minecraft/server-1.20.1-win-x64.lock.json", json + "\n");
Console.WriteLine($"{files.Length} files, {files.Sum(file => file.Size):N0} bytes.");
