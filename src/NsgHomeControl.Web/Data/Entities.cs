using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Web.Data;

/// <summary>A person who may sign in: an administrator sets nsgHomeControl up, everyone else in the household operates the devices.</summary>
public sealed class User
{
    public int Id { get; set; }
    public string UserName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? Email { get; set; }
    /// <summary>Null: no local password (signs in through MatIdentity only).</summary>
    public string? PasswordHash { get; set; }
    /// <summary>The <c>sub</c> of MatIdentity once the account is linked.</summary>
    public string? ExternalSubject { get; set; }
    public string Role { get; set; } = Roles.User;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public static class Roles
{
    public const string Admin = "Admin";
    public const string User = "User";
}

/// <summary>A sign-in. The cookie names it; a session that ended (sign-out, back-channel logout of MatIdentity) signs the next request out.</summary>
public sealed class UserSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public int UserId { get; set; }
    public User? User { get; set; }
    /// <summary>The claim <c>sid</c> of MatIdentity's ID token, for the back-channel logout.</summary>
    public string? IdentitySessionId { get; set; }
    /// <summary>The ID token of the sign-in, sent as <c>id_token_hint</c> when signing out at MatIdentity.</summary>
    public string? IdToken { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresUtc { get; set; }
    public DateTime? EndedUtc { get; set; }
}

/// <summary>The settings (one row).</summary>
public sealed class HomeSettings
{
    public int Id { get; set; } = 1;
    /// <summary>The history tells when somebody is at home: it is deleted after this many days.</summary>
    public int KeepDays { get; set; } = 90;
    /// <summary>For so many hours the comfort rules leave a device alone that somebody operated; null: four.</summary>
    public int? HandHours { get; set; }
    /// <summary>Until then all comfort rules rest. The year 9999: until somebody switches them on again.</summary>
    public DateTime? PausedUntilUtc { get; set; }
}

/// <summary>A rule: when the weather is so, devices shall be like that. What it says in detail is in <see cref="Spec"/>.</summary>
public sealed class Rule
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public RuleLevel Level { get; set; }
    public RuleMode Mode { get; set; }
    /// <summary>The rank among rules of the same level: the lowest number wins.</summary>
    public int Rank { get; set; }
    /// <summary>The <see cref="RuleSpec"/> as JSON.</summary>
    public string Spec { get; set; } = "{}";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public HomeRule Read() => new(Id, Name, Level, Mode, HomeJson.Read<RuleSpec>(Spec));
}

/// <summary>Devices of any system that belong together: rules and scenes name them like one device.</summary>
public sealed class DeviceGroup
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public List<Device> Devices { get; set; } = [];
}

/// <summary>Several devices with one press. What it does in detail is in <see cref="Spec"/>.</summary>
public sealed class Scene
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Icon { get; set; } = "play";
    /// <summary>The place among the buttons of the overview: the lowest number comes first.</summary>
    public int Rank { get; set; }
    /// <summary>The <see cref="SceneSpec"/> as JSON.</summary>
    public string Spec { get; set; } = "{}";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;

    public HomeScene Read() => new(Id, Name, Icon, HomeJson.Read<SceneSpec>(Spec));
}

/// <summary>A place: where the devices are and which weather counts for them.</summary>
public sealed class Place
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public double Latitude { get; set; }
    public double Longitude { get; set; }
    public List<Room> Rooms { get; set; } = [];
}

public sealed class Room
{
    public int Id { get; set; }
    public int PlaceId { get; set; }
    public Place? Place { get; set; }
    public string Name { get; set; } = string.Empty;
    /// <summary>The order in the overview; rooms nobody has sorted follow their names.</summary>
    public int Rank { get; set; }
}

public static class RoomOrder
{
    public static IOrderedEnumerable<Room> InOrder(this IEnumerable<Room> rooms) => rooms.OrderBy(r => r.Rank).ThenBy(r => r.Name, StringComparer.Create(Infrastructure.Ui.De, true));
}

/// <summary>The connection to one account of a vendor.</summary>
public sealed class HomeSystem
{
    public int Id { get; set; }
    /// <summary>The <see cref="ConnectorType.Id"/>: tahoma, toshiba, demo.</summary>
    public string Type { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>What was entered in the form (user name, password), encrypted.</summary>
    public string? Settings { get; set; }
    /// <summary>What the connector keeps between two starts (the token of its sign-in), encrypted.</summary>
    public string? Memory { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>A device of a system. What the administrator changed stands beside what the system says, so reading the list again never overwrites it.</summary>
public sealed class Device
{
    public int Id { get; set; }
    public int SystemId { get; set; }
    public HomeSystem? System { get; set; }
    /// <summary>The name of the device in its system; stays the same for good.</summary>
    public string Key { get; set; } = string.Empty;
    public string VendorName { get; set; } = string.Empty;
    public string VendorType { get; set; } = string.Empty;
    public DeviceKind VendorKind { get; set; }
    /// <summary>The name given here; null: the one of the system.</summary>
    public string? OwnName { get; set; }
    /// <summary>The type chosen here; null: the one of the system.</summary>
    public DeviceKind? OwnKind { get; set; }
    public int? RoomId { get; set; }
    public Room? Room { get; set; }
    public List<DeviceGroup> Groups { get; set; } = [];
    /// <summary>Not shown in the overview.</summary>
    public bool Hidden { get; set; }
    /// <summary>The system does not list it any more.</summary>
    public bool Gone { get; set; }
    /// <summary>The direction its window faces, in degrees clockwise from north (90 = east, 180 = south).</summary>
    public int? Facing { get; set; }
    /// <summary>The gusts its maker allows (km/h).</summary>
    public int? WindLimit { get; set; }
    /// <summary>In front of a door: no rule brings it down, so nobody is locked out.</summary>
    public bool NeverDown { get; set; }
    /// <summary>Until then nothing moves it: window cleaners, craftsmen.</summary>
    public DateTime? LockedUntilUtc { get; set; }
    /// <summary>How far the rules are with this device, as JSON (<see cref="DeviceMemory"/>).</summary>
    public string? Automation { get; set; }
    /// <summary>What it can do and its last known state, as JSON: shown until the system is connected again.</summary>
    public string Features { get; set; } = "{}";
    public string State { get; set; } = "{}";
    public DateTime? StateUtc { get; set; }

    public string Name => OwnName ?? VendorName;
    public DeviceKind Kind => OwnKind ?? VendorKind;
}

public enum EntrySource
{
    /// <summary>Somebody in nsgHomeControl.</summary>
    App = 0,
    /// <summary>At the wall switch, with the remote control or in the vendor's app.</summary>
    Outside = 1,
    /// <summary>nsgHomeControl itself: an outage, a connection that is back.</summary>
    System = 2,
    /// <summary>A rule.</summary>
    Rule = 3,
    /// <summary>A scene somebody started.</summary>
    Scene = 4,
}

public enum EntryOutcome
{
    /// <summary>Sent, the answer is still to come.</summary>
    Sent = 0,
    Done = 1,
    Failed = 2,
    /// <summary>Another command came before it was finished.</summary>
    Replaced = 3,
    /// <summary>Nobody knows: the connection broke before the answer.</summary>
    Unknown = 4,
    /// <summary>Only a note, nothing that could succeed or fail.</summary>
    Note = 5,
    /// <summary>A note about something that went wrong.</summary>
    Problem = 6,
    /// <summary>Only what a rule would have done.</summary>
    Observed = 7,
}

/// <summary>A line of the history: what happened when, why, and how it ended.</summary>
public sealed class Entry
{
    public int Id { get; set; }
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedUtc { get; set; }
    public int? DeviceId { get; set; }
    public Device? Device { get; set; }
    /// <summary>The name of the device or system at that time; stays when it is deleted.</summary>
    public string Subject { get; set; } = string.Empty;
    public EntrySource Source { get; set; }
    /// <summary>Who it was, for administrators only.</summary>
    public string? Person { get; set; }
    /// <summary>The name of the rule or scene at that time, and why the rule acted.</summary>
    public string? Rule { get; set; }
    public string? Reason { get; set; }
    public string Text { get; set; } = string.Empty;
    public EntryOutcome Outcome { get; set; }
    public string? Detail { get; set; }
    public string? OrderId { get; set; }
}
