using System.Security.Cryptography;

namespace DoomsMagic;

public class Models
{
    static string Scratch() => Path.Combine(AppPaths.Data, "profiles-" + Guid.NewGuid().ToString("N") + ".json");

    [Fact]
    public void TestMigrationSwitchAndRemoval()
    {
        string file = Scratch();
        Directory.CreateDirectory(AppPaths.Data);
        // A file written before profiles carried screen context, a key scope or a discovery snapshot.
        const string id = "3f0c7a52-9a57-4a41-8f0e-0d6f6f0c2b11";
        File.WriteAllText(file, "{\"profiles\":[{\"id\":\"" + id + "\",\"name\":\"\",\"kind\":\"OpenAI compatible\"," +
            "\"endpoint\":\"https://example.com/chat\",\"model\":\"first\",\"header\":\"Authorization\",\"bearer\":true," +
            "\"control\":false,\"template\":\"{}\",\"path\":\"\"}],\"selected\":\"" + id + "\"," +
            "\"voice\":{\"enabled\":true,\"id\":\"voice\",\"model\":\"speech\"}}");
        var models = Preferences.Load(file);
        var first = models.Active!;
        Assert.True(first.UsesScreen);
        Assert.True(models.Voice.Enabled);
        Assert.Equal(id + "/" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("OpenAI compatible https://example.com/chat"))),
            first.Account);
        var second = new Profile();
        Assert.False(second.UsesScreen);
        second = second with { Endpoint = first.Endpoint, Model = "second" };
        models.Use(second);
        models.Save(file);
        models = Preferences.Load(file);
        Assert.Equal(second, models.Active);
        Assert.NotEqual(first.Account, second.Account);
        models.Use(first);
        Assert.Equal(2, models.Profiles.Count);
        models.Remove(first);
        models.Save(file);
        var restored = Preferences.Load(file);
        Assert.Null(restored.Active);
        Assert.Equal(new[] { second }, restored.Profiles);
        Assert.Equal("voice", restored.Voice.Id);
    }

    [Fact]
    public void TestSwitchRoutesToSelectedModel()
    {
        var library = new Preferences();
        var primary = new Profile { Model = "first" };
        var alternative = new Profile { Model = "second" };
        foreach (var profile in new[] { primary, alternative, primary })
        {
            library.Use(profile);
            var settings = library.Active!;
            using var request = new Provider(settings, "").Request("Hello", Array.Empty<byte>());
            var body = JsonNode.Parse(request.Content!.ReadAsStream());
            Assert.Equal(profile.Model, body!["model"]!.GetValue<string>());
        }
        string before = primary.Account;
        Assert.NotEqual(before, alternative.Account);
        primary = primary with { Endpoint = "https://example.org/other" };
        library.Use(primary);
        Assert.Equal(2, library.Profiles.Count);
        Assert.NotEqual(before, primary.Account);
    }
}
