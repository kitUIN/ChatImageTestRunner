#:property PublishAot=false
// Maintainer tool. Run from the runner root with the original, trusted installations:
// dotnet run --file tools/RuntimeLock.cs -- ../ChatImage <zulu-17.0.12-home>
// Inspect and commit the resulting lock together with any changes to the launch adapter.
using System.Security.Cryptography;
using System.Text.Json;

if (args.Length != 2)
    throw new ArgumentException("Expected a ChatImage checkout and Zulu 17.0.12 directory.");
string dist = Path.Combine(args[0], "tests/.local/forge-dist/client-1.20.1-47.4.32");
string java = args[1];
string gradle = Environment.GetEnvironmentVariable("GRADLE_USER_HOME") ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gradle");
var files = new Dictionary<string, LockedFile>(StringComparer.Ordinal);

static JsonElement ReadMetadata(string file, string expected)
{
    byte[] data = File.ReadAllBytes(file);
    if (Convert.ToHexStringLower(SHA256.HashData(data)) != expected)
        throw new InvalidDataException($"Metadata changed in {file}");
    return JsonSerializer.Deserialize<JsonElement>(data);
}

void Add(string relative, string source, string? sha1 = null)
{
    using var input = File.OpenRead(source);
    if (sha1 != null && Convert.ToHexStringLower(SHA1.HashData(input)) != sha1)
        throw new InvalidDataException($"Upstream digest mismatch for {relative}");
    input.Position = 0;
    var entry = new LockedFile(relative, Convert.ToHexStringLower(SHA256.HashData(input)), input.Length);
    if (files.TryGetValue(relative, out var original) && original != entry)
        throw new InvalidDataException($"Conflicting sources for {relative}");
    files[relative] = entry;
}

var forge = ReadMetadata(Path.Combine(dist, "versions/1.20.1-forge-47.4.32/1.20.1-forge-47.4.32.json"),
    "9af3d5ee62d9ee9c4664f4320a77157eebb4af8aded1acc6da87242d19888127");
var vanilla = ReadMetadata(Path.Combine(dist, "versions/1.20.1/1.20.1.json"),
    "2fd6966ab8f75942995164e4e50e748e235869145c80a1b40a6b7e8819810fc4");
foreach (var library in forge.GetProperty("libraries").EnumerateArray()
             .Concat(vanilla.GetProperty("libraries").EnumerateArray()))
{
    string name = library.GetProperty("name").GetString()!;
    if (library.TryGetProperty("rules", out _) && !name.EndsWith(":natives-windows", StringComparison.Ordinal))
        continue;
    var artifact = library.GetProperty("downloads").GetProperty("artifact");
    string relative = "libraries/" + artifact.GetProperty("path").GetString();
    string source = Path.Combine(dist, relative);
    if (!File.Exists(source))
    {
        string[] id = name.Split(':');
        string folder = Path.Combine(gradle, "caches/modules-2/files-2.1", id[0], id[1], id[2]);
        source = Directory.GetFiles(folder, Path.GetFileName(relative), SearchOption.AllDirectories).Single();
    }
    Add(relative, source, artifact.GetProperty("sha1").GetString());
}
// Preserve the official classpath order. Forge locates the patched game by Maven
// coordinates under libraryDirectory, separately from the bootstrap classpath.
string[] classPath = files.Keys.ToArray();
foreach (string path in new[]
{
    "net/minecraft/client/1.20.1-20230612.114412/client-1.20.1-20230612.114412-extra.jar",
    "net/minecraft/client/1.20.1-20230612.114412/client-1.20.1-20230612.114412-srg.jar",
    "net/minecraftforge/forge/1.20.1-47.4.32/forge-1.20.1-47.4.32-client.jar",
    "net/minecraftforge/forge/1.20.1-47.4.32/forge-1.20.1-47.4.32-universal.jar",
    "net/minecraftforge/fmlcore/1.20.1-47.4.32/fmlcore-1.20.1-47.4.32.jar",
    "net/minecraftforge/javafmllanguage/1.20.1-47.4.32/javafmllanguage-1.20.1-47.4.32.jar",
    "net/minecraftforge/lowcodelanguage/1.20.1-47.4.32/lowcodelanguage-1.20.1-47.4.32.jar",
    "net/minecraftforge/mclanguage/1.20.1-47.4.32/mclanguage-1.20.1-47.4.32.jar"
})
    Add("libraries/" + path, Path.Combine(dist, "libraries", path));

string index = Path.Combine(dist, "assets/indexes/5.json");
Add("assets/indexes/5.json", index, vanilla.GetProperty("assetIndex").GetProperty("sha1").GetString());
var assets = JsonSerializer.Deserialize<JsonElement>(File.ReadAllBytes(index));
foreach (var item in assets.GetProperty("objects").EnumerateObject())
{
    // The silent boot test only reads visual resources from this index.
    if (item.Name.EndsWith(".ogg", StringComparison.Ordinal) || item.Name == "minecraft/sounds.json" ||
        (item.Name.StartsWith("minecraft/lang/", StringComparison.Ordinal) &&
         item.Name != "minecraft/lang/en_us.json" && item.Name != "minecraft/lang/zh_cn.json"))
        continue;
    string key = item.Value.GetProperty("hash").GetString()!;
    string path = $"assets/objects/{key[..2]}/{key}";
    Add(path, Path.Combine(dist, path), key);
}

Add("java/release", Path.Combine(java, "release"));
if (files["java/release"].Sha256 != "6a0d69d2ba4b2e9c5a84d085be552ead4275216512c4b9efbd72e6ee15369b16")
    throw new InvalidDataException("Expected Zulu 17.0.12+7-LTS, Windows x64.");
foreach (string folder in new[] { "bin", "conf", "legal", "lib" })
foreach (string file in Directory.EnumerateFiles(Path.Combine(java, folder), "*", SearchOption.AllDirectories))
{
    string relative = Path.GetRelativePath(java, file).Replace('\\', '/');
    if (folder == "bin" && relative != "bin/java.exe" && Path.GetExtension(file) != ".dll")
        continue;
    if (relative is "lib/src.zip" or "lib/ct.sym" || Path.GetExtension(file) == ".lib")
        continue;
    Add("java/" + relative, file);
}
Add("java/DISCLAIMER", Path.Combine(java, "DISCLAIMER"));

var manifest = new
{
    Jvm = forge.GetProperty("arguments").GetProperty("jvm"),
    Game = forge.GetProperty("arguments").GetProperty("game"),
    ClassPath = classPath,
    Files = files.Values.OrderBy(item => item.Path, StringComparer.Ordinal)
};
string json = JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true, NewLine = "\n" });
File.WriteAllText("src/Runner.Minecraft/forge-1.20.1-win-x64.lock.json", json + "\n");
Console.WriteLine($"{files.Count} files, {files.Values.Sum(file => file.Size):N0} bytes.");

record LockedFile(string Path, string Sha256, long Size);
