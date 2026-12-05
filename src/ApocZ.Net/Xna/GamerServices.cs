using System.Collections;
using System.Collections.ObjectModel;

// The parts of XNA's gamer services that the game uses (see docs/networking.md). There is no Xbox Live:
// one local profile is signed in, it may use online sessions (LAN), and the trial-mode and Guide calls do nothing.
namespace Microsoft.Xna.Framework.GamerServices;

public abstract class Gamer
{
    /// <summary>The player's name. The port sets it from profile.json (through the non-public setter).</summary>
    public string Gamertag { get; internal set; } = "";
    public string DisplayName => Gamertag;
    public object? Tag { get; set; }
    public bool IsDisposed { get; internal set; }

    internal static readonly SignedInGamerCollection SignedInList = new();
    public static SignedInGamerCollection SignedInGamers => SignedInList;

    public override string ToString() => Gamertag;
}

public sealed class SignedInGamer : Gamer
{
    internal SignedInGamer(string gamertag, PlayerIndex index) { Gamertag = gamertag; PlayerIndex = index; }

    public PlayerIndex PlayerIndex { get; }
    public bool IsSignedInToLive => true;
    public bool IsGuest => false;
    public GamerPrivileges Privileges { get; } = new();
    public GamerPresence Presence { get; } = new();

    public static event EventHandler<SignedInEventArgs>? SignedIn;
    public static event EventHandler<SignedOutEventArgs>? SignedOut;

    internal static void RaiseSignedIn(SignedInGamer gamer) => SignedIn?.Invoke(null, new SignedInEventArgs(gamer));
    internal static void RaiseSignedOut(SignedInGamer gamer) => SignedOut?.Invoke(null, new SignedOutEventArgs(gamer));
}

public sealed class SignedInEventArgs(SignedInGamer gamer) : EventArgs
{
    public SignedInGamer Gamer { get; } = gamer;
}

public sealed class SignedOutEventArgs(SignedInGamer gamer) : EventArgs
{
    public SignedInGamer Gamer { get; } = gamer;
}

/// <summary>A live, read-only view of a list of gamers. The game enumerates it with the nested struct enumerator,
/// so its name and shape must match XNA's.</summary>
public class GamerCollection<T> : ReadOnlyCollection<T>, IEnumerable<T> where T : Gamer
{
    internal GamerCollection(List<T> list) : base(list) { }

    public new GamerCollectionEnumerator GetEnumerator() => new((List<T>)Items);
    IEnumerator<T> IEnumerable<T>.GetEnumerator() => GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public struct GamerCollectionEnumerator : IEnumerator<T>
    {
        List<T>.Enumerator _inner;
        internal GamerCollectionEnumerator(List<T> list) => _inner = list.GetEnumerator();
        public T Current => _inner.Current;
        object IEnumerator.Current => Current;
        public bool MoveNext() => _inner.MoveNext();
        public void Dispose() => _inner.Dispose();
        void IEnumerator.Reset() => throw new NotSupportedException();
    }
}

public sealed class SignedInGamerCollection : GamerCollection<SignedInGamer>
{
    internal readonly List<SignedInGamer> List;
    internal SignedInGamerCollection() : this([]) { }
    SignedInGamerCollection(List<SignedInGamer> list) : base(list) => List = list;

    public SignedInGamer? this[PlayerIndex index] => List.FirstOrDefault(g => g.PlayerIndex == index);
}

public enum GamerPrivilegeSetting { Blocked, Everyone, FriendsOnly }

public sealed class GamerPrivileges
{
    public bool AllowOnlineSessions => true;
    public bool AllowPurchaseContent => false;
    public bool AllowTradeContent => false;
    public bool AllowProfileViewing => true;
    public bool AllowPremiumContent => true;
    public GamerPrivilegeSetting AllowCommunication => GamerPrivilegeSetting.Everyone;
    public GamerPrivilegeSetting AllowUserCreatedContent => GamerPrivilegeSetting.Everyone;
}

/// <summary>Only stored; the game sets it as a number, so the names here are just the common ones.</summary>
public enum GamerPresenceMode { None, SinglePlayer, Multiplayer, AtMenu, Paused, WaitingInLobby, StartingGame, FreePlay, GameOver }

public sealed class GamerPresence
{
    public GamerPresenceMode PresenceMode { get; set; }
    public int PresenceValue { get; set; }
}

public sealed class GamerProfile { }

public sealed class InviteAcceptedEventArgs : EventArgs
{
    internal InviteAcceptedEventArgs(SignedInGamer gamer, bool isCurrentSession) { Gamer = gamer; IsCurrentSession = isCurrentSession; }
    public SignedInGamer Gamer { get; }
    public bool IsCurrentSession { get; }
}

public static class Guide
{
    public static bool IsTrialMode => SimulateTrialMode;
    public static bool SimulateTrialMode { get; set; }
    public static bool IsVisible => false;
    public static bool IsScreenSaverEnabled { get; set; }

    public static void ShowSignIn(int paneCount, bool onlineOnly) { }
    public static void ShowGameInvite(PlayerIndex player, IEnumerable<Gamer> recipients) { }
    public static void ShowMarketplace(PlayerIndex player) { }
    public static void ShowComposeMessage(PlayerIndex player, string text, IEnumerable<Gamer> recipients) { }
}

public static class GamerServicesDispatcher
{
    public static bool IsInitialized { get; private set; }
    public static IntPtr WindowHandle { get; set; }

    /// <summary>Signs in the one local profile. Its name is "Player" until the port renames it (profile.json).</summary>
    public static void Initialize(IServiceProvider? serviceProvider)
    {
        if (IsInitialized) return;
        IsInitialized = true;
        if (Gamer.SignedInList.List.Count == 0)
        {
            var gamer = new SignedInGamer("Player", PlayerIndex.One);
            Gamer.SignedInList.List.Add(gamer);
            SignedInGamer.RaiseSignedIn(gamer);
        }
    }

    public static void Update() { }
}

public sealed class GamerServicesComponent(Game game) : GameComponent(game)
{
    public override void Initialize()
    {
        GamerServicesDispatcher.Initialize(Game.Services);
        base.Initialize();
    }

    public override void Update(GameTime gameTime)
    {
        GamerServicesDispatcher.Update();
        base.Update(gameTime);
    }
}
