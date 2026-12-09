using System;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace HIDE.Services.Auth
{
    /// <summary>
    /// C# port of Levelist's LevelistApi.java — uses same Xoeris backend
    /// /api/database1/* with X-Levelist-App-Secret header.
    /// </summary>
    public static class XoerisAuthService
    {
        private const string BaseUserUrl = "/api/database1/user/";
        private const string LoginUrl = "/api/database1/login";
        private const string RequestOtpUrl = "/api/database1/request-otp";
        private const string UpdateProfileUrl = "/api/database1/update-profile";
        private const string AppSecret = "levelist-dev-secret-123";

        private static readonly HttpClient Http = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        private static async Task<(bool ok, string? error, JsonObject? json)> PostJsonAsync(string url, JsonObject payload)
        {
            try
            {
                var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
                req.Headers.Add("X-Levelist-App-Secret", AppSecret);
                using var resp = await Http.SendAsync(req);
                string body = await resp.Content.ReadAsStringAsync();
                if (resp.IsSuccessStatusCode)
                {
                    try
                    {
                        var json = JsonNode.Parse(body) as JsonObject ?? new JsonObject { ["raw"] = body };
                        return (true, null, json);
                    }
                    catch
                    {
                        return (true, null, new JsonObject { ["raw"] = body });
                    }
                }
                else
                {
                    string err = $"Error code: {(int)resp.StatusCode}";
                    try
                    {
                        var je = JsonNode.Parse(body) as JsonObject;
                        if (je != null && je["error"] != null)
                        {
                            err = je["error"]!.ToString();
                            if (je["details"] != null) err += ": " + je["details"]!.ToString();
                        }
                    }
                    catch { }
                    if (string.IsNullOrWhiteSpace(body) == false && err.StartsWith("Error code:")) err = body;
                    return (false, err, null);
                }
            }
            catch (Exception ex)
            {
                return (false, ex.Message, null);
            }
        }

        /// <summary>LevelistApi.signUpOrUpdate — POST /api/database1/user/{username} {email,password_hash,otp}</summary>
        public static Task<(bool ok, string? error, JsonObject? json)> SignUpOrUpdateAsync(string username, string email, string password, string otp)
        {
            var payload = new JsonObject { ["email"] = email, ["password_hash"] = password, ["otp"] = otp };
            string url = BaseUserUrl + Uri.EscapeDataString(username);
            return PostJsonAsync(url, payload);
        }

        /// <summary>LevelistApi.login — POST /login {identifier,password,device_id,otp?,remember_device}</summary>
        public static Task<(bool ok, string? error, JsonObject? json)> LoginAsync(string identifier, string password, string deviceId, string? otp, bool rememberDevice)
        {
            var payload = new JsonObject
            {
                ["identifier"] = identifier,
                ["password"] = password,
                ["device_id"] = deviceId,
                ["remember_device"] = rememberDevice
            };
            if (!string.IsNullOrWhiteSpace(otp)) payload["otp"] = otp;
            return PostJsonAsync(LoginUrl, payload);
        }

        /// <summary>LevelistApi.requestOtp — POST /request-otp {email}</summary>
        public static Task<(bool ok, string? error, JsonObject? json)> RequestOtpAsync(string email)
        {
            var payload = new JsonObject { ["email"] = email };
            return PostJsonAsync(RequestOtpUrl, payload);
        }

        /// <summary>LevelistApi.updateProfile — POST /update-profile {email,otp,newUsername?,newEmail?,newPassword?}</summary>
        private const string GoogleLoginUrl = "/api/database1/google-login";
        private const string GithubLoginUrl = "/api/database1/github-login";
        private const string SyncUrl = "/api/database1/sync";

        public static Task<(bool ok, string? error, JsonObject? json)> GoogleLoginAsync(string credential)
        {
            var payload = new JsonObject { ["credential"] = credential };
            return PostJsonAsync(GoogleLoginUrl, payload);
        }

        public static Task<(bool ok, string? error, JsonObject? json)> GithubLoginAsync(string code, string? redirectUri = null)
        {
            var payload = new JsonObject { ["code"] = code };
            if (!string.IsNullOrWhiteSpace(redirectUri)) payload["redirect_uri"] = redirectUri;
            return PostJsonAsync(GithubLoginUrl, payload);
        }

        public static async Task<(bool ok, string? error, JsonObject? user)> SyncSubscriptionAsync(string token)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, SyncUrl);
                if (!string.IsNullOrWhiteSpace(token))
                {
                    req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                }
                req.Headers.Add("X-HIDE-App-Secret", "hide-dev-secret-123");
                using var resp = await Http.SendAsync(req);
                string body = await resp.Content.ReadAsStringAsync();
                if (resp.IsSuccessStatusCode)
                {
                    var node = JsonNode.Parse(body) as JsonObject;
                    var userObj = node?["user"] as JsonObject ?? node;
                    if (userObj != null)
                    {
                        string tier = userObj["subscription_tier"]?.ToString() ?? "free";
                        string status = userObj["subscription_status"]?.ToString() ?? "active";
                        string role = userObj["role"]?.ToString() ?? "user";
                        bool isAdmin = userObj["is_admin"]?.GetValue<bool>() ?? (role == "admin" || tier == "admin");
                        AuthSession.SetSubscription(tier, status, role, isAdmin);
                        return (true, null, userObj);
                    }
                    return (true, null, null);
                }
                return (false, $"HTTP {(int)resp.StatusCode}: {body}", null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message, null);
            }
        }
    }
}
