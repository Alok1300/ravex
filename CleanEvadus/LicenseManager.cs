using System;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace CleanEvadus;

public sealed class LicenseVerifyResult
{
    public bool Ok { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public string BoundIp { get; set; } = string.Empty;
    public bool LockIp { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string CurrentIp { get; set; } = string.Empty;
    public string Announcement { get; set; } = string.Empty;
}

public sealed class LicenseManager
{
    private readonly string _cachePath;
    private readonly HttpClient _http;

    public string DeviceId { get; }
    public string DeviceName { get; }

    public LicenseManager(string appDataFolder)
    {
        Directory.CreateDirectory(appDataFolder);
        _cachePath = Path.Combine(appDataFolder, "license.dat");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
        DeviceName = Environment.MachineName;
        DeviceId = ComputeStableDeviceId();
    }

    private static string ComputeStableDeviceId()
    {
        string machineGuid = string.Empty;
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Cryptography");
            machineGuid = key?.GetValue("MachineGuid")?.ToString() ?? string.Empty;
        }
        catch
        {
            // Fallback below
        }

        string raw = $"{machineGuid}|{Environment.MachineName}|{Environment.OSVersion.VersionString}|{Environment.ProcessorCount}";
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public async Task<string?> GetPublicIpAsync()
    {
        try
        {
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(4));
            string ip = (await _http.GetStringAsync("https://api.ipify.org", cts.Token)).Trim();
            return string.IsNullOrWhiteSpace(ip) ? null : ip;
        }
        catch
        {
            return null;
        }
    }

    public async Task<LicenseVerifyResult> VerifyAsync(string rawCode)
    {
        string code = (rawCode ?? string.Empty).Trim().ToUpperInvariant();
        if (string.IsNullOrWhiteSpace(code))
        {
            return new LicenseVerifyResult
            {
                Ok = false,
                Reason = "missing_code",
                Message = "Please enter an access code."
            };
        }

        string? publicIp = await GetPublicIpAsync();

        try
        {
            var payload = new
            {
                p_code = code,
                p_device_id = DeviceId,
                p_device_name = DeviceName,
                p_ip_address = publicIp
            };

            using var request = new HttpRequestMessage(HttpMethod.Post, SupabaseConfig.VerifyRpcEndpoint);
            request.Headers.Add("apikey", SupabaseConfig.PublishableKey);
            request.Headers.Add("Authorization", $"Bearer {SupabaseConfig.PublishableKey}");
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var response = await _http.SendAsync(request);
            string body = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                return new LicenseVerifyResult
                {
                    Ok = false,
                    Reason = "network_error",
                    Message = $"Server returned {(int)response.StatusCode}: {response.ReasonPhrase}",
                    CurrentIp = publicIp ?? "Unknown"
                };
            }

            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var result = new LicenseVerifyResult
            {
                Ok = root.TryGetProperty("ok", out var okProp) && okProp.GetBoolean(),
                Status = root.TryGetProperty("status", out var stProp) ? stProp.GetString() ?? "" : "",
                Reason = root.TryGetProperty("reason", out var rsProp) ? rsProp.GetString() ?? "" : "",
                Message = root.TryGetProperty("message", out var msgProp) ? msgProp.GetString() ?? "" : "",
                Label = root.TryGetProperty("label", out var lblProp) ? lblProp.GetString() ?? "" : "",
                BoundIp = root.TryGetProperty("bound_ip", out var bipProp) && bipProp.ValueKind == JsonValueKind.String
                    ? bipProp.GetString() ?? "" : "",
                LockIp = root.TryGetProperty("lock_ip", out var lipProp) && lipProp.ValueKind == JsonValueKind.True,
                Announcement = root.TryGetProperty("announcement", out var annProp) && annProp.ValueKind == JsonValueKind.String
                    ? annProp.GetString() ?? "" : "",
                CurrentIp = publicIp ?? "Server-detected"
            };

            if (root.TryGetProperty("expires_at", out var expProp) && expProp.ValueKind == JsonValueKind.String)
            {
                if (DateTimeOffset.TryParse(expProp.GetString(), out var parsed))
                {
                    result.ExpiresAt = parsed;
                }
            }

            if (result.Ok)
            {
                SaveCachedCode(code);
            }

            return result;
        }
        catch (Exception ex)
        {
            return new LicenseVerifyResult
            {
                Ok = false,
                Reason = "exception",
                Message = $"Unable to reach licensing server: {ex.Message}",
                CurrentIp = publicIp ?? "Unknown"
            };
        }
    }

    public void SaveCachedCode(string code)
    {
        try
        {
            byte[] plain = Encoding.UTF8.GetBytes(code.Trim().ToUpperInvariant());
            byte[] encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
            File.WriteAllBytes(_cachePath, encrypted);
        }
        catch
        {
            // Non-fatal
        }
    }

    public string? LoadCachedCode()
    {
        try
        {
            if (!File.Exists(_cachePath)) return null;
            byte[] encrypted = File.ReadAllBytes(_cachePath);
            byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            return null;
        }
    }

    public void ClearLocalLicense()
    {
        try
        {
            if (File.Exists(_cachePath)) File.Delete(_cachePath);
        }
        catch
        {
            // Ignore
        }
    }

    public static string MaskCode(string code)
    {
        if (string.IsNullOrWhiteSpace(code) || code.Length <= 8) return code;
        return $"{code[..4]}••••{code[^4..]}";
    }
}
