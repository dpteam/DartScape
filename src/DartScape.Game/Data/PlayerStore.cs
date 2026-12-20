using System;
using System.Collections.Generic;
using System.IO;
using DartScape.Core.Configuration;
using DartScape.Core.Diagnostics;
using DartScape.Core.Protocol;
using DartScape.Core.Security;
using DartScape.Game;

namespace DartScape.Game.Data
{
    /// <summary>Why an account or character could not be opened, when it was not simply missing.</summary>
    public enum AccountFailure
    {
        None = 0,
        /// <summary>No account and registration is disabled.</summary>
        Unknown = 1,
        /// <summary>The account exists and the password does not match.</summary>
        BadPassword = 2,
        /// <summary>A file exists but could not be read; it must not be overwritten with defaults.</summary>
        Unreadable = 3
    }

    /// <summary>
    /// Loads and saves player characters.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Persistence is deliberately boring: one INI-shaped text file per account under
    /// <c>data/characters</c>, written to a temporary file and then swapped in with
    /// <see cref="File.Replace"/>, so a power cut or a failed save leaves the previous good
    /// file intact. A database would be nicer at ten thousand accounts and considerably
    /// worse at ten, and this project is one world on one machine.
    /// </para>
    /// <para>
    /// Accounts and characters live in the same file because there is exactly one
    /// character per account in this game — no character-select screen, no shared bank
    /// to reconcile.
    /// </para>
    /// <para>
    /// A character file that exists but cannot be read is treated as an error, not as a
    /// missing file. Falling back to empty defaults on a transient read error let the next
    /// logout overwrite the real character with that empty one.
    /// </para>
    /// </remarks>
    public sealed class PlayerStore
    {
        private readonly string _characterDir;
        private readonly string _accountDir;
        private readonly int _startX;
        private readonly int _startY;
        private readonly int _startPlane;
        private readonly object _sync = new object();
        private readonly Dictionary<string, int> _privileges = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        public PlayerStore(ServerConfig config)
        {
            if (config == null) throw new ArgumentNullException("config");

            string root = config.Resolve(config.DataDir);
            _characterDir = Path.Combine(root, "characters");
            _accountDir = Path.Combine(root, "accounts");
            _startX = config.StartX;
            _startY = config.StartY;
            _startPlane = config.StartPlane;

            Directory.CreateDirectory(_characterDir);
            Directory.CreateDirectory(_accountDir);

            Log.Info("Store", "Characters: {0}", _characterDir);
        }

        /// <summary>Number of account files on disk.</summary>
        public int AccountCount
        {
            get
            {
                try
                {
                    return Directory.GetFiles(_accountDir, "*.ini").Length;
                }
                catch (Exception)
                {
                    return 0;
                }
            }
        }

        /// <summary>Privilege level for a name key, 0 when unknown.</summary>
        public int GetPrivilege(string nameKey)
        {
            lock (_sync)
            {
                int privilege;
                return _privileges.TryGetValue(nameKey, out privilege) ? privilege : 0;
            }
        }

        /// <summary>Grants or revokes privileges and persists the change.</summary>
        public void SetPrivilege(string nameKey, int privilege)
        {
            lock (_sync)
            {
                _privileges[nameKey] = privilege;
            }

            IniConfig account = IniConfig.Load(AccountPath(nameKey));
            account.Set("account.privilege", privilege.ToString());
            if (!account.Save())
            {
                Log.Warning("Store", "Could not persist privilege for {0}.", nameKey);
            }
        }

        private string AccountPath(string nameKey)
        {
            return Path.Combine(_accountDir, SafeName(nameKey) + ".ini");
        }

        private string CharacterPath(string nameKey)
        {
            return Path.Combine(_characterDir, SafeName(nameKey) + ".ini");
        }

        /// <summary>
        /// Maps a normalised name to a file name injectively.
        /// </summary>
        /// <remarks>
        /// The old mapping collapsed spaces, hyphens and underscores all to <c>_</c>, so
        /// "dart power", "dart-power" and "dart_power" resolved to the same character file
        /// and could overwrite each other. Letters, digits and the underscore keep their
        /// own safe representation (so existing simple accounts keep their files); every
        /// other character is escaped as <c>~</c> followed by its four hex digits. Since
        /// <c>~</c> is never emitted literally, the encoding is one-to-one.
        /// </remarks>
        private static string SafeName(string nameKey)
        {
            var sb = new System.Text.StringBuilder(nameKey.Length + 8);
            foreach (char raw in nameKey)
            {
                char c = char.ToLowerInvariant(raw);

                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')
                {
                    sb.Append(c);
                }
                else
                {
                    sb.Append('~').Append(((int)c).ToString("x4"));
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// Loads the character for <paramref name="name"/>, creating the account when it
        /// does not exist and registration is enabled.
        /// </summary>
        /// <returns>The player, or <c>null</c> when the login must be refused.</returns>
        public Player LoadOrCreate(string name, string password, out bool created)
        {
            AccountFailure failure;
            return LoadOrCreate(name, password, out created, out failure);
        }

        /// <summary>
        /// Loads the character for <paramref name="name"/>, reporting why a refusal happened.
        /// </summary>
        public Player LoadOrCreate(string name, string password, out bool created, out AccountFailure failure)
        {
            created = false;
            failure = AccountFailure.None;

            if (!VerifyOrCreateAccount(name, password, out created, out failure)) return null;
            return LoadPlayer(name, created, out failure);
        }

        /// <summary>
        /// Verifies the password (or creates the account when missing and allowed) without
        /// loading the character yet.
        /// </summary>
        /// <remarks>
        /// Split from loading so a duplicate login can verify credentials, evict and save
        /// the old session, and only then read the character file — reading first would
        /// load stale on-disk state and lose the old session's unsaved progress. A wrong
        /// password must never kick the legitimate player.
        /// </remarks>
        public bool VerifyOrCreateAccount(string name, string password, out bool created, out AccountFailure failure)
        {
            created = false;
            failure = AccountFailure.None;

            string display = TextEncoding.DisplayName(name);
            string key = TextEncoding.NormaliseName(name);
            if (string.IsNullOrEmpty(key))
            {
                failure = AccountFailure.Unknown;
                return false;
            }

            lock (_sync)
            {
                string accountPath = AccountPath(key);
                bool accountExists = File.Exists(accountPath);

                if (!accountExists)
                {
                    if (!AllowRegistration)
                    {
                        failure = AccountFailure.Unknown;
                        return false;
                    }

                    if (!CreateAccount(key, display, password))
                    {
                        failure = AccountFailure.Unreadable;
                        return false;
                    }

                    created = true;
                    Log.Info("Store", "Created account '{0}'.", display);
                    return true;
                }

                if (!IsReadableFile(accountPath))
                {
                    Log.Warning("Store", "Account file for '{0}' is unreadable; refusing login rather than overwriting it.", display);
                    failure = AccountFailure.Unreadable;
                    return false;
                }

                IniConfig account = IniConfig.Load(accountPath);
                string storedHash = account.GetString("account.password", "");
                if (string.IsNullOrEmpty(storedHash))
                {
                    Log.Warning("Store", "Account file for '{0}' has no password hash; refusing login.", display);
                    failure = AccountFailure.Unreadable;
                    return false;
                }

                if (!PasswordHasher.Verify(password, storedHash))
                {
                    Log.Info("Store", "Wrong password for '{0}'.", display);
                    failure = AccountFailure.BadPassword;
                    return false;
                }

                return true;
            }
        }

        /// <summary>
        /// Loads the character for an account whose credentials have already been checked.
        /// </summary>
        /// <returns>The player, or <c>null</c> when the character file is unreadable.</returns>
        public Player LoadPlayer(string name, bool created, out AccountFailure failure)
        {
            failure = AccountFailure.None;

            string display = TextEncoding.DisplayName(name);
            string key = TextEncoding.NormaliseName(name);
            if (string.IsNullOrEmpty(key))
            {
                failure = AccountFailure.Unknown;
                return null;
            }

            lock (_sync)
            {
                string accountPath = AccountPath(key);
                if (!File.Exists(accountPath) || !IsReadableFile(accountPath))
                {
                    failure = AccountFailure.Unreadable;
                    return null;
                }

                string characterPath = CharacterPath(key);
                var player = new Player
                {
                    Name = display,
                    NameKey = key,
                    NewAccount = created
                };

                string storedName = null;
                if (File.Exists(characterPath))
                {
                    if (!ReadCharacter(player, characterPath, out storedName))
                    {
                        failure = AccountFailure.Unreadable;
                        return null;
                    }
                    player.HasSavedCharacter = true;
                }
                else
                {
                    ApplyStarterState(player);
                }

                IniConfig account = IniConfig.Load(accountPath);
                player.Privilege = account.GetInt("account.privilege", 0);
                _privileges[key] = player.Privilege;

                // A character saved before case was preserved carries the old title-cased
                // display name ("Dartpower"). On the next login with the player's own casing
                // ("DartPower") rewrite the stored name so the display is corrected once and
                // stays corrected even without a logout save.
                if (storedName != null && !string.Equals(storedName, display, StringComparison.Ordinal))
                {
                    UpdateStoredDisplayName(characterPath, display);
                }

                if (!string.Equals(account.GetString("account.name", null), display, StringComparison.Ordinal))
                {
                    account.Set("account.name", display);
                    account.Save();
                }

                return player;
            }
        }

        private bool AllowRegistration
        {
            get { return _allowRegistration; }
        }

        private bool _allowRegistration = true;

        /// <summary>Enables or disables account creation at runtime.</summary>
        public void SetAllowRegistration(bool allow)
        {
            _allowRegistration = allow;
        }

        /// <summary>
        /// True when an existing file can actually be read. A zero-length file is treated
        /// as damaged rather than as an empty character/account, because loading defaults
        /// and saving on logout would destroy whatever the file was meant to hold.
        /// </summary>
        private static bool IsReadableFile(string path)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length == 0) return false;

                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    var buffer = new byte[1024];
                    while (stream.Read(buffer, 0, buffer.Length) > 0)
                    {
                    }
                }

                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private bool CreateAccount(string key, string display, string password)
        {
            string path = AccountPath(key);
            string temporary = path + ".tmp";

            try
            {
                var account = IniConfig.Create(temporary);
                account.Set("account.name", display);
                account.Set("account.key", key);
                account.Set("account.password", PasswordHasher.Hash(password));
                account.Set("account.privilege", "0");
                account.Set("account.createdAt", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));

                if (!account.Save())
                {
                    DeleteTemporary(temporary);
                    return false;
                }

                SwapIntoPlace(temporary, path);
                return true;
            }
            catch (Exception ex)
            {
                DeleteTemporary(temporary);
                Log.Exception("Store", ex, "Could not create account " + key);
                return false;
            }
        }

        /// <summary>
        /// Swaps a fully written temporary file into place. Never deletes the only good copy
        /// first: <see cref="File.Replace"/> replaces atomically when the destination exists,
        /// and a failure leaves the old file untouched for the caller's cleanup.
        /// </summary>
        private static void SwapIntoPlace(string temporary, string destination)
        {
            if (File.Exists(destination))
            {
                File.Replace(temporary, destination, null);
            }
            else
            {
                File.Move(temporary, destination);
            }
        }

        private static void DeleteTemporary(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (Exception)
            {
                // Best effort; the temp file is not the good copy.
            }
        }

        private void ApplyStarterState(Player player)
        {
            player.RecalculateLevels();
            player.RestoreStats();

            // A small starter kit so a new player is not defenceless.
            player.Inventory.Add(995, 250);        // coins
            player.Inventory.Add(1351, 1);         // bronze axe
            player.Inventory.Add(1265, 1);         // bronze pickaxe
            player.Inventory.Add(590, 1);          // tinderbox
            player.Inventory.Add(303, 1);          // small fishing net
            player.Inventory.Add(315, 10);         // shrimp
        }

        // -- serialisation ----------------------------------------------------

        /// <summary>
        /// Reads a saved character into <paramref name="player"/>.
        /// </summary>
        /// <param name="storedName">The display name currently persisted in the file.</param>
        /// <returns><c>false</c> when the file is unreadable or damaged.</returns>
        private bool ReadCharacter(Player player, string path, out string storedName)
        {
            storedName = null;

            if (!IsReadableFile(path))
            {
                Log.Warning("Store", "Character file {0} could not be read; refusing to load it.", path);
                return false;
            }

            IniConfig file = IniConfig.Load(path);

            // A readable file without even the character's name is not a valid save. Refuse
            // it instead of loading defaults that the next logout would persist over it.
            storedName = file.GetString("character.name", null);
            if (string.IsNullOrEmpty(storedName))
            {
                Log.Warning("Store", "Character file {0} has no character record; refusing to load it.", path);
                return false;
            }

            player.Position = new Position(
                file.GetInt("position.x", _startX),
                file.GetInt("position.y", _startY),
                file.GetInt("position.plane", _startPlane));

            player.LastPosition = player.Position;
            player.Gender = file.GetInt("appearance.gender", 0);
            player.HeadIcon = file.GetInt("appearance.headIcon", -1);
            player.RunEnabled = file.GetBool("movement.run", false);
            player.RunEnergy = file.GetInt("movement.energy", 10000);

            for (int i = 0; i < 12; i++)
            {
                player.Appearance[i] = file.GetInt("appearance.part" + i, DefaultAppearance(i, player.Gender));
            }

            for (int i = 0; i < Skills.Count; i++)
            {
                player.Experience[i] = file.GetInt("skill." + i + ".xp", 0);
            }

            player.RecalculateLevels();

            // Restore current hitpoints from the save instead of healing to maximum. The
            // other current levels have no save entries and are reset to base; hitpoints is
            // then put back through the property so CurrentLevel follows it.
            int savedHitpoints = file.GetInt("skill.hitpoints.current", player.MaxHitpoints);
            player.RestoreStats();
            if (savedHitpoints < 1) savedHitpoints = player.MaxHitpoints;
            if (savedHitpoints > player.MaxHitpoints) savedHitpoints = player.MaxHitpoints;
            player.Hitpoints = savedHitpoints;

            LoadContainer(player.Inventory, file, "inventory");
            LoadContainer(player.Equipment, file, "equipment");
            LoadContainer(player.Bank, file, "bank");

            RebuildEquipmentVisuals(player);
            player.AppearanceDirty = true;
            return true;
        }

        /// <summary>
        /// Rewrites only the stored <c>character.name</c> when a save carries the old casing.
        /// </summary>
        /// <remarks>
        /// The rest of the character is already loaded in memory and will be written by the
        /// normal logout save; this small rewrite corrects the persisted label immediately.
        /// </remarks>
        private static void UpdateStoredDisplayName(string path, string display)
        {
            try
            {
                IniConfig file = IniConfig.Load(path);
                file.Set("character.name", display);
                if (file.Save())
                {
                    Log.Info("Store", "Updated stored display name to '{0}'.", display);
                }
            }
            catch (Exception ex)
            {
                Log.Warning("Store", "Could not update stored display name in {0}: {1}", path, ex.Message);
            }
        }

        private static void LoadContainer(ItemContainer container, IniConfig file, string prefix)
        {
            container.Clear();
            for (int i = 0; i < container.Size; i++)
            {
                string raw = file.GetString(prefix + "." + i, null);
                if (string.IsNullOrEmpty(raw)) continue;

                int separator = raw.IndexOf(':');
                if (separator <= 0) continue;

                int id;
                int amount;
                if (!int.TryParse(raw.Substring(0, separator), out id)) continue;
                if (!int.TryParse(raw.Substring(separator + 1), out amount)) continue;

                container.Set(i, id, amount);
            }
        }

        /// <summary>Writes a player's state to disk atomically.</summary>
        /// <remarks>
        /// Persisted fields: character name/key/save time, position (x, y, plane),
        /// appearance (gender, head icon, twelve body parts), movement (run flag and
        /// energy), experience for every skill, current hitpoints, and the inventory,
        /// equipment and bank containers. Everything else — poison, skull, combat targets,
        /// pending actions, other boosted current levels — is session state and is not
        /// persisted.
        /// </remarks>
        public bool Save(Player player)
        {
            if (player == null || string.IsNullOrEmpty(player.NameKey)) return false;

            lock (_sync)
            {
                string path = CharacterPath(player.NameKey);
                string temporary = path + ".tmp";

                try
                {
                    IniConfig file = IniConfig.Create(temporary);
                    file.Set("character.name", player.Name);
                    file.Set("character.key", player.NameKey);
                    file.Set("character.savedAt", DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"));

                    file.Set("position.x", player.Position.X.ToString());
                    file.Set("position.y", player.Position.Y.ToString());
                    file.Set("position.plane", player.Position.Plane.ToString());

                    file.Set("appearance.gender", player.Gender.ToString());
                    file.Set("appearance.headIcon", player.HeadIcon.ToString());
                    for (int i = 0; i < 12; i++) file.Set("appearance.part" + i, player.Appearance[i].ToString());

                    file.Set("movement.run", player.RunEnabled ? "true" : "false");
                    file.Set("movement.energy", player.RunEnergy.ToString());

                    for (int i = 0; i < Skills.Count; i++)
                    {
                        file.Set("skill." + i + ".xp", player.Experience[i].ToString());
                    }
                    file.Set("skill.hitpoints.current", player.Hitpoints.ToString());

                    SaveContainer(player.Inventory, file, "inventory");
                    SaveContainer(player.Equipment, file, "equipment");
                    SaveContainer(player.Bank, file, "bank");

                    // Check the write before touching the real file. Ignoring Save()'s false
                    // return and then deleting the good character is how a failed save used
                    // to wipe a character out.
                    if (!file.Save())
                    {
                        DeleteTemporary(temporary);
                        Log.Warning("Store", "Could not write temporary character file for {0}.", player.Name);
                        return false;
                    }

                    SwapIntoPlace(temporary, path);
                    return true;
                }
                catch (Exception ex)
                {
                    DeleteTemporary(temporary);
                    Log.Exception("Store", ex, "Could not save " + player.Name);
                    return false;
                }
            }
        }

        private static void SaveContainer(ItemContainer container, IniConfig file, string prefix)
        {
            for (int i = 0; i < container.Size; i++)
            {
                ItemStack stack = container[i];
                file.Set(prefix + "." + i, stack.IsEmpty ? "" : stack.Id + ":" + stack.Amount);
            }
        }

        /// <summary>Saves every online player. Called on a clean shutdown.</summary>
        public int SaveAll(World world)
        {
            int saved = 0;
            if (world == null) return 0;

            Player[] players = world.Players;
            for (int i = 0; i < players.Length; i++)
            {
                Player p = players[i];
                if (p == null || !p.Online) continue;
                if (Save(p)) saved++;
            }
            return saved;
        }

        /// <summary>Rebuilds the visual equipment array from the worn items.</summary>
        public static void RebuildEquipmentVisuals(Player player)
        {
            for (int i = 0; i < player.EquipmentVisual.Length; i++) player.EquipmentVisual[i] = ItemStack.Empty;

            // Client slot order: hat, cape, amulet, weapon, body, shield, arms(empty),
            // legs, head(empty), hands, feet, beard(empty).
            int[] mapping = { 0, 1, 2, 3, 4, 5, -1, 7, -1, 9, 10, -1 };

            for (int i = 0; i < mapping.Length; i++)
            {
                if (mapping[i] < 0) continue;
                player.EquipmentVisual[i] = player.Equipment[mapping[i]];
            }
        }

        /// <summary>Sensible default appearance so a new character is not naked-invisible.</summary>
        public static int DefaultAppearance(int index, int gender)
        {
            switch (index)
            {
                case 0: return 0;     // head model
                case 1: return 18;    // chest
                case 2: return 26;    // arms
                case 3: return 33;    // hands
                case 4: return 36;    // legs
                case 5: return 42;    // feet
                case 6: return 10;    // beard (male only)
                case 7: return 1;     // hair colour
                case 8: return 2;     // torso colour
                case 9: return 3;     // leg colour
                case 10: return 4;    // feet colour
                case 11: return 0;    // skin colour
                default: return 0;
            }
        }
    }
}
