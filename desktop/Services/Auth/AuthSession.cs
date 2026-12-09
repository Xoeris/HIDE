using System;
using System.IO;
using System.Text.Json.Nodes;

namespace HIDE.Services.Auth
{
    /// <summary>
    /// Mirrors Levelist's SharedPreferences "levelist_prefs" backed by %APPDATA%\HIDE\auth.json.
    /// Keys: is_logged_in, user_email, user_display_name, device_id
    /// No JWT — boolean flag + server TrustedDevices via device_id, same as Levelist.
    /// </summary>
    public static class AuthSession
    {
        private static readonly string AuthPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "HIDE", "auth.json");

        private static bool _isLoggedIn;
        private static string _userEmail = "";
        private static string _userDisplayName = "";
        private static string _deviceId = "";
        private static string _token = "";
        private static string _subscriptionTier = "free";
        private static string _subscriptionStatus = "active";
        private static string _role = "user";
        private static bool _isAdmin;

        static AuthSession() => Load();

        public static bool IsLoggedIn => _isLoggedIn;
        public static string Token => _token ?? "";
        public static void SetToken(string token) { _token = token ?? ""; Save(); }
        public static string UserEmail => _userEmail ?? "";
        public static string UserDisplayName => _userDisplayName ?? "";
        public static string SubscriptionTier => _subscriptionTier ?? "free";
        public static string SubscriptionStatus => _subscriptionStatus ?? "active";
        public static string Role => _role ?? "user";
        public static bool IsAdmin => _isAdmin || _role == "admin" || _subscriptionTier.ToLowerInvariant() == "admin";
        public static bool IsProOrUltra => IsAdmin || _subscriptionTier.Equals("pro", StringComparison.OrdinalIgnoreCase) || _subscriptionTier.Equals("ultra", StringComparison.OrdinalIgnoreCase);

        public static string DeviceId
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_deviceId))
                {
                    _deviceId = Guid.NewGuid().ToString("N");
                    Save();
                }
                return _deviceId;
            }
        }

        public static void SetLoggedIn(string email, string username, string token = "", string tier = "free", string status = "active", string role = "user", bool isAdmin = false)
        {
            _isLoggedIn = true;
            _userEmail = (email ?? "").Trim();
            _userDisplayName = (username ?? "").Trim();
            if (!string.IsNullOrWhiteSpace(token)) _token = token;
            if (!string.IsNullOrWhiteSpace(tier)) _subscriptionTier = tier.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(status)) _subscriptionStatus = status;
            if (!string.IsNullOrWhiteSpace(role)) _role = role;
            _isAdmin = isAdmin || _role == "admin" || _subscriptionTier == "admin";
            Save();
        }

        public static void SetSubscription(string tier, string status, string role, bool isAdmin)
        {
            if (!string.IsNullOrWhiteSpace(tier)) _subscriptionTier = tier.ToLowerInvariant();
            if (!string.IsNullOrWhiteSpace(status)) _subscriptionStatus = status;
            if (!string.IsNullOrWhiteSpace(role)) _role = role;
            _isAdmin = isAdmin || _role == "admin" || _subscriptionTier == "admin";
            Save();
        }

        public static void UpdateProfile(string? newEmail, string? newUsername)
        {
            if (!string.IsNullOrWhiteSpace(newEmail)) _userEmail = newEmail!.Trim();
            if (!string.IsNullOrWhiteSpace(newUsername)) _userDisplayName = newUsername!.Trim();
            Save();
        }

        public static void Logout()
        {
            _isLoggedIn = false;
            _userEmail = "";
            _userDisplayName = "";
            _token = "";
            _subscriptionTier = "free";
            _subscriptionStatus = "active";
            _role = "user";
            _isAdmin = false;
            // keep deviceId for trusted device
            Save();
        }

        private static void Load()
        {
            try
            {
                if (!File.Exists(AuthPath)) return;
                var node = JsonNode.Parse(File.ReadAllText(AuthPath)) as JsonObject;
                if (node == null) return;
                _isLoggedIn = node["is_logged_in"]?.GetValue<bool>() ?? false;
                _userEmail = node["user_email"]?.ToString() ?? "";
                _userDisplayName = node["user_display_name"]?.ToString() ?? node["userDisplayName"]?.ToString() ?? "";
                _token = node["xoeris_token"]?.ToString() ?? "";
                _deviceId = node["device_id"]?.ToString() ?? node["deviceId"]?.ToString() ?? "";
                _subscriptionTier = node["subscription_tier"]?.ToString() ?? "free";
                _subscriptionStatus = node["subscription_status"]?.ToString() ?? "active";
                _role = node["role"]?.ToString() ?? "user";
                _isAdmin = node["is_admin"]?.GetValue<bool>() ?? false;
                if (_role == "admin" || _subscriptionTier.ToLowerInvariant() == "admin") _isAdmin = true;
                // compat with old stub settings.json keys
                if (string.IsNullOrWhiteSpace(_userDisplayName) && node["UserDisplayName"] != null)
                    _userDisplayName = node["UserDisplayName"]!.ToString();
                if (string.IsNullOrWhiteSpace(_userEmail) && node["user_email"] == null && node["UserEmail"] != null)
                    _userEmail = node["UserEmail"]!.ToString();
            }
            catch { }
        }

        private static void Save()
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(AuthPath)!);
                var obj = new JsonObject
                {
                    ["is_logged_in"] = _isLoggedIn,
                    ["user_email"] = _userEmail,
                    ["user_display_name"] = _userDisplayName,
                    ["xoeris_token"] = _token,
                    ["subscription_tier"] = _subscriptionTier,
                    ["subscription_status"] = _subscriptionStatus,
                    ["role"] = _role,
                    ["is_admin"] = _isAdmin,
                    ["device_id"] = string.IsNullOrWhiteSpace(_deviceId) ? Guid.NewGuid().ToString("N") : _deviceId
                };
                if (string.IsNullOrWhiteSpace(_deviceId)) _deviceId = obj["device_id"]!.ToString();
                File.WriteAllText(AuthPath, obj.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            }
            catch { }
        }
    }
}
