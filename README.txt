Ryujinx - OpenPak Edition
=========================

Thank you for downloading this build.

This is a special version of the Ryujinx emulator with OpenPak online support built in. You do not need to install extra programs, edit your hosts file, or set up certificates to play online. Everything is handled by the emulator itself.


WHAT YOU GET
------------

- OpenPak online play in supported games
- OpenPak account sign-in and online profile
- Friends list, friend codes, friend requests and game invites
- Cloud saves for supported games
- Splatoon 3 OpenVerse posting and Splatoon 2 voice-room support
- The real Switch HOME Menu (qLaunch) with OpenPak additions
- Player counts on supported games
- Mod Store, online schedules, shader caches and more


OPENPAK ONLINE PLAY
-------------------

Games that support OpenPak are marked in your library. For these games, online play connects to the OpenPak servers automatically when you launch the game.

You can also see how many people are playing a supported game right from your library. Hover over the player count to see if any of your friends are playing that game.

OpenPak also keeps your online identity in sync:
- Your OpenPak nickname and profile picture are shown to other players
- Your game history and play time are saved to your OpenPak account
- In-game notifications let you know when friends come online or send you a request


HOW TO LOG IN
-------------

1. Create a free OpenPak account at openpak.org (or click "Create an account / Log in" inside the emulator).

2. Verify your email address. You will need to click the link sent to your inbox.

3. For online play, link your Discord account to your OpenPak account. You can do this on the OpenPak website using their verification bot.

4. In Ryujinx, open Settings (or use the OpenPak menu at the top) and go to the "OpenPak" page.

5. Click "Sign in" and enter your OpenPak email and password.
   - If you do not have an account yet, you can tick "Create a new OpenPak account" in that same window and enter a nickname.
   - The button below the sign-in fields opens the OpenPak website if you prefer to register there.

6. Once signed in, your account card shows your nickname, friend code and profile picture. You can change your nickname and picture from this page. Make sure to verify your e-mail.

7. Close and restart the game after signing in so it picks up your online profile.

If you use more than one OpenPak account, the emulator will show a "Who's playing?" picker so you can choose which account to use. You can also link your OpenPak account from the HOME Menu's user page.


FRIENDS AND PLAYERS
-------------------

OpenPak has its own friends system:
- Add friends using their friend code (SW-XXXX-XXXX-XXXX)
- Accept or decline incoming friend requests
- See who is online and what they are playing
- Receive Switch-style notifications and game invites
- Open your Friends list with Ctrl+F or from the OpenPak menu

Under the OpenPak menu you will also find:
- "My lobby" - the players currently in your lobby
- "Recently met" - the last people you played with
- Reporting tools if you run into a problem player


CLOUD SAVES - HOW THEY WORK AND HOW TO DOWNLOAD THEM
----------------------------------------------------

Cloud saves use the same save system as the Switch Online service and work with OpenPak-compatible games. Your saves are linked to your OpenPak account, so your progress is not lost if you reinstall the emulator or move to another PC.

Automatic sync:
- The emulator checks your cloud saves when a game starts and keeps them in sync in the background.
- If your local save folder is empty but a cloud save exists, you will be asked if you want to download it when you launch the game.

How to download a cloud save manually:
1. Make sure the game is not running. If it is running, close it first.
2. In your game list, right-click the game.
3. Click "Download cloud save (OpenPak)".
4. Confirm that you want to replace your local save with the latest cloud save.
5. A progress window will show the download. When it finishes, start the game and your cloud progress will be there.

How to upload a save manually:
1. Make sure the game is not running.
2. Right-click the game and choose "Upload cloud save (OpenPak)".
3. Wait for the upload to finish.

Notes:
- You must be signed in to your OpenPak account to use cloud saves.
- Downloading a cloud save replaces the local save for that game.
- If you launch without downloading when the prompt appears, your new local progress may overwrite the cloud save on the next sync.
- In the right-click menu you may also see "Download online schedule (OpenPak)" for games that need the current online schedule data. This is downloaded and installed automatically, and can be re-downloaded from the same menu at any time.


HOME MENU / QLAUNCH
-------------------

This build can run the real Switch HOME Menu taken from your installed firmware. Open it from "Actions > HOME Menu" or from the OpenPak menu > "qLaunch".

qLaunch options:
- Launch the HOME Menu automatically when the emulator starts
- Load it in the background so the window appears with the menu ready
- Open the HOME Menu in full screen
- Show .xci game cards as virtual game cards in the HOME Menu
- Choose what the Album button opens: Sphaira or the classic hbmenu
- Choose a color theme: Automatic, Basic White, Basic Black, or a custom theme installed on your SD card
- Open the SD card folder, open the installed themes, or remove the installed custom theme
- Launch the HOME Menu directly from the qLaunch window

OpenPak additions to the HOME Menu (firmware 22.5.0 is required for these):
- An OpenPak logo and texts
- A Themes page with support for custom themes
- Live controller pictures and button symbols
- Profile banners, animated banners and badges
- Discord avatar decorations and rounded profile pictures
- A larger friend picture in notifications
- The emulator's own notifications
- Virtual game cards for .xci files
- A "Ryujinx | OpenPak" settings section inside the HOME Menu for changing emulator options such as resolution, anti-aliasing, filters, aspect ratio, docked/handheld mode and graphics backend

If you prefer the untouched HOME Menu, enable "Original HOME Menu (without the OpenPak additions)" in the qLaunch window. Online play and friends will still work. You can also return to the standard emulator launcher whenever you like.


SPLATOON 3 POSTING AND SPLATOON 2 VOICE ROOM
--------------------------------------------

Some games open a browser page for certain features. This build supports those pages (applets):

- Splatoon 3 mailbox posting: when you post to OpenVerse, the "Post to OpenVerse" page opens in your default browser. Your latest album screenshot is loaded automatically. Choose your post options and confirm. After the page says you are done, close the page and return to the game.
- Splatoon 2 voice room: when the game opens the voice-chat lobby, the OpenPak voice lobby page opens in your default browser. Use the page to join or set up your room, then return to the game.

Keep the browser tab open until you finish, then close it or return to Ryujinx. The game will continue once the page completes.

QUICK START CHECKLIST
---------------------

1. Install your firmware and add your games as usual.
2. Create an OpenPak account, verify your email, and link Discord for online play.
3. Sign in under Settings > OpenPak.
4. Restart the game after signing in.
5. Change Multiplayer Mode inside of ryujinx to "Disabled".
6. Launch a supported game and play online.
7. Right-click any game to download or upload its cloud save.


NOTES
-----

- This is an independent, non-commercial community project. It is not affiliated with, endorsed by, or associated with Nintendo.
- You must provide your own legally obtained games and firmware, just like with the original Ryujinx.
- Online features require an internet connection and a valid OpenPak account.
- Mods are disabled for Splatoon 3 online play to keep matches fair for everyone.
- More help is available from the OpenPak menu: Wiki, Website and Discord links.

If any issue exists regarding this build please contact me through the OpenPak discord Kiiya (@kiiya_). 
I made this because I felt like it was necessary, I am not part of staff nor the team.
