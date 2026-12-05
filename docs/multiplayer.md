# Multiplayer

How to host and join games with other players, chat, and set up your network. The original's online play ran
on Xbox Live, which is gone; ApocZ Native brings it back with its own networking, written from scratch, over
your local network or to an address you type in.

## Before you play

- **Each player needs their own copy** of ApocZ Native, installed with the game.
- **Each player needs their own name.** The game tells players apart by name, and a session turns away a
  player whose name is already in it. Set yours on the **Set Character** screen: click the name at the top,
  or press Y (see [controls](controls.md#set-character)).

## Hosting

From the main menu, choose **Multiplayer → Create Session**. Players on your network see your session in their
list and can join it.

### Private sessions

**Multiplayer → Create Private Session** creates a session nobody sees in their list. The game shows you its code
at the top left, such as `ZK4-91P`; give it to the players you want. They type it into **Multiplayer → Add Address**
(in any case, with or without the dash), and the session appears in their list; without the code it stays hidden,
and joining is refused. Every player in the session knows the code, so it stays private when the host leaves. The
code also shows above the chat line while you type.

## Joining on your local network

Open **Multiplayer**. Sessions on your network appear in the list on the right, with the host's name, the
number of players and the ping. Click a session to join it, or move to it with the arrow keys or D-pad and
press Enter or A. Only sessions with a free place are listed.

Sessions are found by broadcast, so the players need to be on the same local network (the same subnet).

## Joining by address

To join a host outside your local network, for example one who has forwarded a port on their router, or one
on the same VPN:

1. Choose **Multiplayer → Add Address**. (The same box takes a private session's code; see
   [Private sessions](#private-sessions).)
2. Type the host's IP address or host name, such as `192.168.1.20` or `friend.example.org`.
3. Press Enter.

The game looks for a session there straight away; it then shows in the list like a LAN one, and you join it
the same way. Without a port, the game tries every game port (31416–31431). To aim at one port, add it after a
colon: `203.0.113.5:31417`.

Addresses are saved and checked every time the list refreshes. They are stored under `Network.Addresses` in
`settings.json`, where you can also add or remove them by hand (see [settings](settings.md#network)).

**Hosting for players outside your network:** forward TCP and UDP port 31416 on your router to the computer
that hosts. If you run more than one copy on that computer, the second copy uses 31417, and so on (see
[Ports](#ports)).

## Chat

In a session, press Enter or `/` to open a chat line, type, and press Enter to send it; Esc closes the line.
Messages from everyone appear at the top left as "Name: message". Chat needs a keyboard.

## Voice chat

Voice chat is by distance, as v1.3 promised: you hear other survivors within about 100 yards (91 m), louder the
closer they are, from their direction, and muffled when a building is between you. Players in your party (the game's
clan) hear each other anywhere on the map.

- **Talking:** hold B, or the mouse's side button (push to talk, the default). **Settings → Audio → Voice Chat**
  can switch to voice activation, which talks whenever your microphone hears you (and is the way to talk with a
  controller), or turn voice chat off.
- **Quality:** **Settings → Audio → Voice Quality** sets what you send: **Modern** (the default, clear speech at
  about 32 kbit/s), **Classic** (about 8 kbit/s, like an Xbox 360 headset) or **Uncompressed** (about 770 kbit/s,
  for a local network).
- **On screen:** a speaker icon at the bottom left shows while you can be heard (gold), and beside the name of each
  player you hear talking. It appears only for speech loud enough to hear, so a held talk button with silence shows
  nothing, though quieter speech is still sent. The icons hide with the HUD.

Your microphone is the system's default recording device.

## When the host leaves

The session carries on: the player who joined earliest among those remaining becomes the new host. A player
who stops responding for 10 seconds is dropped from the session. A private session stays private, and the new host
is shown its code.

The pause menu's **Invite Friend** is dimmed: it opened the Xbox friends list, which has no equivalent on PC.
Use **Add Address**, or a private session's code, instead.

## Ports

| Protocol | Ports | Used for |
|---|---|---|
| UDP | 31416–31431 | Finding sessions, fast game messages |
| TCP | 31416–31431 | Joining, messages that must arrive |

Each running copy of the game takes the first free port in that range, for both UDP and TCP: the first copy
on a computer uses 31416, a second copy 31417, and so on, up to 16 copies.

## Firewall

**Windows:** if Windows Defender Firewall asks about ApocZ-Native, allow it on **private** networks.
Otherwise, add inbound rules for UDP and TCP ports 31416–31431.

**Linux with ufw:**

```bash
sudo ufw allow 31416:31431/udp
sudo ufw allow 31416:31431/tcp
```

**Linux with firewalld:**

```bash
sudo firewall-cmd --permanent --add-port=31416-31431/udp --add-port=31416-31431/tcp
sudo firewall-cmd --reload
```

## Not yet

- LAN play has so far been tested with several copies of the game on one computer, not yet across separate
  computers.
- Addresses must be IPv4 addresses or host names; IPv6 addresses aren't supported.
