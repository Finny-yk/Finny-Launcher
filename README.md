MC LAUNCHER - README
====================

WHAT IS THIS?
-------------
A small Minecraft launcher. It keeps a list of Minecraft "versions". Each
version is just a saved launch command. You pick one, type a player name,
and press Play. It also lets you browse and install mods, resource packs,
modpacks and shaders from Modrinth straight into the right folder.

It plays in offline mode (no Microsoft login needed).


FIRST START
-----------
The first time you run the app it asks:

    "Are You A Normal User Or An Internet Cafe's Administrator?"

  * Normal User
      You get every feature, always. There is no password and no admin mode.
      Pick this if the PC is yours.

  * Internet Cafe Administrator
      You set a password (at least 4 characters, typed twice). The app then
      opens with admin mode ON. Later, admin mode is OFF until someone enters
      the password. Pick this for shared PCs where customers should only be
      able to play, not change things.

Your answer and the password are saved in:
    %APPDATA%\FinnyLauncher\access.json
(The password is stored scrambled, not as plain text.)
If you delete that file, the first-start question appears again.


HOW TO PLAY (everyone)
----------------------
1. Open the "Play" tab.
2. Pick a Minecraft version from the list on the left.
3. Type your name in "Offline Player Username".
4. Press "Play This Minecraft Version".
   The launcher window hides while the game runs and comes back afterwards.

If the list is empty, an admin (or a normal user) has to add a version first.


INSTALLING MODS, RESOURCE PACKS, MODPACKS AND SHADERS
-----------------------------------------------------
Use the tabs at the top: Mods, Resource Packs, Modpacks, Shaders.

  Browse
    * Type in the search box to search Modrinth.
    * Keep scrolling down - more results load by themselves, so the list
      never ends.
    * Press "Install" on something you like.
    * Pick "Which Version?" - the launcher finds that version's game folder
      (the ".minecraft" / gameDir in its launch command) and puts the file in
      its mods / resourcepacks / modpacks / shaderpacks folder. If the folder
      does not exist yet, it is created.

  Installed
    * Shows what is already installed for the version you choose.
    * Lets you turn items on or off (an off item gets ".disabled" added to its
      name, so Minecraft ignores it).

Every version has its own folders, so mods for one version never end up in
another.


FOR NORMAL USERS
----------------
You always have all the admin features below. There is no password and no
"ADMIN MODE" badge. Nothing to turn on or off.


FOR ADMINISTRATORS
------------------
Turning admin mode on
    * Press  Alt + R + 4  (hold Alt and R, then press 4).
    * Enter the admin password and press "Unlock".
    * A badge "ADMIN MODE" appears at the top right.

What admin mode unlocks
    * "+" button   - add a new Minecraft version
    * "Edit"       - change a version's name or launch command
    * "Delete"     - remove a version
    * The launch command box under the list
    * "Minecraft Command Line Detected" popup (see below)

Turning admin mode off
    * Press Alt + R + 4 again, then "Turn Off Admin Mode".
    * Do this before you leave the PC so customers cannot change anything.

Changing the admin password
    * Admin mode must be on. Press Alt + R + 4, then "Change Password".
    * Enter the current password, then the new one twice.

Adding a version by hand
    * Press "+", type a name, and paste the full Minecraft launch command
      (the line that starts with "...javaw.exe").

Adding a version automatically
    * While admin mode is on, start Minecraft from ANOTHER launcher.
    * This app notices it and asks:
        "Minecraft Command Line Detected - Do You Want To Add It To Versions?"
    * Press "Yes", check the name, and press "Add". Press "No" to ignore it.
    * Your real login token from the other launcher is NOT saved; it is
      replaced with 0 because this launcher plays offline.

Notes about copied commands
    * Some launchers delete temporary game files when the game closes, so a
      copied command may stop working later. Launchers that keep their game
      files (like Prism or MultiMC) work fine.
    * Very long commands (over about 8000 characters) may not run, because
      Windows limits the length of one line in a .bat file.


BUILDING THE APP
----------------
Put Program.cs and build.bat in the same folder and run build.bat.
It creates MCLauncher.exe. If an icon.ico (or dirt.ico) is in the folder, it
is used as the app icon. The build needs the .NET Framework 4.8.1 reference
assemblies. If the build fails, read build.log.


IF SOMETHING GOES WRONG
-----------------------
* Forgot the admin password:
    delete %APPDATA%\FinnyLauncher\access.json and start the app again.
* Mods installed to the wrong place:
    check that the version's launch command contains --gameDir "<folder>".
    Edit the version (admin mode) and fix that path.
* Game does not start:
    open the version in Edit and check the launch command; a wrong Java path
    or a missing folder is the usual cause.
