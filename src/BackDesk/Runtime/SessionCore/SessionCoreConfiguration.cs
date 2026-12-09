using System.Text.Json;

namespace BackDesk.Runtime.SessionCore;

internal sealed record SessionCoreInstanceConfiguration
{
    public required string Name { get; init; }
    public required string UserName { get; init; }
    public string Domain { get; init; } = ".";
    public uint KeyboardLayout { get; init; } = 0x0409;
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 720;

    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Name) || Name.Length > 15 || Name.Any(char.IsControl) ||
            Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Invalid SessionCore instance name.");
        if (string.IsNullOrWhiteSpace(UserName) || UserName.Any(char.IsControl) || UserName.Contains('\\'))
            throw new InvalidDataException("Invalid SessionCore instance account.");
        if (string.IsNullOrWhiteSpace(Domain) || Domain.Any(char.IsControl))
            throw new InvalidDataException("Invalid SessionCore instance domain.");
        if (Width is < 320 or > 8192 || Height is < 240 or > 8192)
            throw new InvalidDataException("Invalid SessionCore RDP dimensions.");
    }

    internal string CredentialUserName()
    {
        if (UserName.Contains('@')) return UserName;
        var credentialDomain = Domain == "." ? Environment.MachineName : Domain;
        return credentialDomain + "\\" + UserName;
    }
}

internal sealed record SessionCoreHostConfiguration
{
    public int Schema { get; init; } = 1;
    public int AgentSessionLimit { get; init; } = 2;
    public required SessionCoreInstanceConfiguration[] Instances { get; init; }

    internal void Validate()
    {
        if (Schema != 1 || AgentSessionLimit is < 1 or > 16 || Instances.Length == 0 ||
            Instances.Select(value => value.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != Instances.Length)
            throw new InvalidDataException("Invalid SessionCore host configuration.");
        foreach (var instance in Instances) instance.Validate();
    }

    internal static string PathFor(string stateDirectory) => Path.Combine(stateDirectory, "session-instances.json");

    internal static SessionCoreHostConfiguration Load(string stateDirectory)
    {
        var value = JsonSerializer.Deserialize<SessionCoreHostConfiguration>(File.ReadAllBytes(PathFor(stateDirectory)), Paths.Json)
            ?? throw new InvalidDataException("Empty SessionCore host configuration.");
        value.Validate();
        return value;
    }

    internal void Save(string stateDirectory)
    {
        Validate();
        var path = PathFor(stateDirectory);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, Paths.Json));
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
