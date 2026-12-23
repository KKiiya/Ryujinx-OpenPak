# SPDX-License-Identifier: MIT
from pathlib import Path
import argparse
import json
import shutil
import subprocess
import tempfile

parser = argparse.ArgumentParser(description="Compile and test the actual OpenPak multi-account store offline.")
parser.add_argument('--dotnet', default=shutil.which('dotnet'), help='Path to dotnet with an installed SDK and reference pack')
args = parser.parse_args()
if not args.dotnet:
    parser.error('dotnet SDK not found; pass --dotnet')
dotnet = Path(args.dotnet).resolve()
sdk = dotnet.parent
versions = list((sdk / 'sdk').glob('*/Roslyn/bincore/csc.dll'))
if not versions:
    raise SystemExit('No SDK compiler found beside dotnet')
compiler = max(versions, key=lambda p: tuple(int(x) for x in p.parents[2].name.split('-')[0].split('.')))
major = compiler.parents[2].name.split('.')[0]
refpacks = [p for p in (sdk / 'packs/Microsoft.NETCore.App.Ref').iterdir() if p.name.startswith(major + '.')]
if not refpacks:
    raise SystemExit('Matching .NET reference pack missing')
refpack = max(refpacks, key=lambda p: tuple(int(x) for x in p.name.split('-')[0].split('.')))
runtimes = [p for p in (sdk / 'shared/Microsoft.NETCore.App').iterdir() if p.name.startswith(major + '.')]
if not runtimes:
    raise SystemExit('Matching .NET runtime missing')
runtime = max(runtimes, key=lambda p: tuple(int(x) for x in p.name.split('-')[0].split('.')))

root = Path(__file__).resolve().parents[2]
source = root / 'src/Ryujinx.Common/OpenPak/OpenPakWebAccount.cs'
temp = tempfile.TemporaryDirectory(prefix='openpak-multi-account-')
out = Path(temp.name)

stub = '''using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Ryujinx.Common.Logging
{
    public enum LogClass { Application }
    public sealed class Tracer { public void Print(LogClass c, string message) { } }
    public static class Logger
    {
        public static Tracer Info { get; } = new();
        public static Tracer Warning { get; } = new();
    }
}

namespace Ryujinx.OpenPak
{
    public sealed class OpenPakResponse
    {
        public int Status;
        public string Body = string.Empty;
    }

    public static class OpenPakConfig
    {
        public static string AccountPath = string.Empty;
        public static string ProfileId() => string.Empty;
        public static string ReadFile(string path) => File.Exists(path) ? File.ReadAllText(path) : string.Empty;
        public static bool WriteAtomically(string path, string contents)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents, new UTF8Encoding(false));
            return true;
        }
    }

    public static class OpenPakNetworkProfile
    {
        public static string Site() => "https://openpak.invalid";
    }

    public static class OpenPakHttp
    {
        public static Func<string, string, string, byte[], IEnumerable<KeyValuePair<string, string>>, OpenPakResponse> Handler =
            (_, _, _, _, _) => OfflineFake.Handle(string.Empty, string.Empty, Array.Empty<byte>(), null);

        public static OpenPakResponse SendPublic(string method, Uri site, string pathAndQuery, string contentType = "",
            byte[] body = null, IEnumerable<KeyValuePair<string, string>> headers = null)
        {
            return OfflineFake.Handle(method, pathAndQuery, body, headers);
        }
    }

    public static class OpenPakSession
    {
        public static Func<string, string> FriendCodeSource = _ => string.Empty;
        public static string FriendCode(string uid) => FriendCodeSource(uid);
        public static Task<string> LinkAsync(string uid, string accountIdToken) => Task.FromResult(string.Empty);
    }

    public static class OfflineFake
    {
        public const string Token1 = "token-account-1";
        public const string Token2 = "token-account-2";
        public const string AccountId1 = "11111111-1111-1111-1111-111111111111";
        public const string AccountId2 = "22222222-2222-2222-2222-222222222222";

        public static OpenPakResponse Handle(string method, string pathAndQuery, byte[] body, IEnumerable<KeyValuePair<string, string>> headers)
        {
            if (method == "POST" && pathAndQuery == "/api/v1/token")
            {
                string json = Encoding.UTF8.GetString(body ?? Array.Empty<byte>());
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                string email = doc.RootElement.GetProperty("email").GetString() ?? string.Empty;
                string token = email.Equals("cagarruta62@gmail.com", StringComparison.OrdinalIgnoreCase) ? Token2 : Token1;
                return new OpenPakResponse
                {
                    Status = 201,
                    Body = "{\\"token\\":\\"" + token + "\\",\\"expires_at\\":\\"2027-01-22T03:00:00Z\\"}",
                };
            }

            if (method == "POST" && pathAndQuery == "/api/v1/me/switch/link")
            {
                return new OpenPakResponse { Status = 200, Body = "{\\"id_token\\":\\"offline-link-token\\"}" };
            }

            if (method == "GET" && pathAndQuery == "/api/v1/me")
            {
                string auth = headers?.FirstOrDefault(h => h.Key == "Authorization").Value ?? string.Empty;
                bool second = auth.EndsWith(Token2, StringComparison.Ordinal);
                string id = second ? AccountId2 : AccountId1;
                string name = second ? "Kiiya2" : "Kiiya";
                string email = second ? "cagarruta62@gmail.com" : "abdel20089@gmail.com";
                string friendCode = second ? "SW-8129-9786-6399" : "SW-7874-5560-6890";
                return new OpenPakResponse
                {
                    Status = 200,
                    Body = "{\\"account_id\\":\\"" + id + "\\",\\"display_name\\":\\"" + name + "\\",\\"email\\":\\"" + email +
                        "\\",\\"email_verified\\":true,\\"friend_code\\":\\"" + friendCode + "\\"}",
                };
            }

            return new OpenPakResponse { Status = 200, Body = "{}" };
        }
    }
}
'''

tests = '''using Ryujinx.OpenPak;
using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Text.Json;

public static class Program
{
    private static string _dir = string.Empty;
    private static int _failures;

    private static void Check(bool condition, string message)
    {
        if (!condition)
        {
            Console.Error.WriteLine("FAIL: " + message);
            _failures++;
        }
    }

    private static void ResetStorage(string json)
    {
        Type type = typeof(OpenPakWebAccount);
        var accounts = (IList)type.GetField("_accounts", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        accounts.Clear();
        type.GetField("_loaded", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, false);
        type.GetField("_active", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, null);
        type.GetField("_profile", BindingFlags.NonPublic | BindingFlags.Static)!.SetValue(null, new OpenPakWebProfile());
        File.WriteAllText(OpenPakConfig.AccountPath, json);
    }

    private static string AccountJson(string active, string accounts)
    {
        return "{\\"Active\\":\\"" + active + "\\",\\"Accounts\\":[" + accounts + "]}";
    }

    private static string Account(string bearer, string accountId, string linkedUid, string email, string displayName, string friendCode = "")
    {
        return "{\\"Bearer\\":\\"" + bearer + "\\",\\"ExpiresAt\\":\\"2027-01-22T03:00:00Z\\",\\"LinkedUid\\":\\"" + linkedUid +
            "\\",\\"AccountId\\":\\"" + accountId + "\\",\\"DisplayName\\":\\"" + displayName + "\\",\\"Email\\":\\"" + email +
            "\\",\\"EmailVerified\\":true,\\"Nickname\\":\\"\\",\\"FriendCode\\":\\"" + friendCode +
            "\\",\\"Pid\\":0,\\"MiiData\\":\\"\\"}";
    }

    private static void TestSecondAccountIsSeparate()
    {
        string uid1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        ResetStorage(AccountJson("uid:" + uid1,
            Account("old-token", "", uid1, "abdel20089@gmail.com", "Kiiya", "7874-5560-6890")));
        OpenPakAccountStatus status = OpenPakWebAccount.SignIn("cagarruta62@gmail.com", "password");
        Check(status == OpenPakAccountStatus.Ok, "second account sign-in succeeds");
        Check(OpenPakWebAccount.StoredCount == 2, "second account is stored alongside the first");
        Check(OpenPakWebAccount.Accounts.Count == 1, "only the already-linked account is listed");
        Check(OpenPakWebAccount.ActiveInfo!.AccountId == OfflineFake.AccountId2, "second account becomes active");
        Check(string.IsNullOrEmpty(OpenPakWebAccount.LinkedUid), "new account starts unlinked");
        Check(!OpenPakWebAccount.ActiveNeedsFreshProfile, "a clean new account does not need stale-link repair");
    }

    private static void TestKnownAccountsWithSameEmailStaySeparate()
    {
        string uid1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        ResetStorage(AccountJson("uid:" + uid1,
            Account("token-1", "33333333-3333-3333-3333-333333333333", uid1, "cagarruta62@gmail.com", "Old")));
        OpenPakAccountStatus status = OpenPakWebAccount.SignIn("cagarruta62@gmail.com", "password");
        Check(status == OpenPakAccountStatus.Ok, "same-email login succeeds");
        Check(OpenPakWebAccount.StoredCount == 2, "a known account id is never merged by email");
        Check(OpenPakWebAccount.ActiveInfo!.AccountId == OfflineFake.AccountId2, "the matching account id is active");
        Check(string.IsNullOrEmpty(OpenPakWebAccount.LinkedUid), "the new account does not inherit the old link");
    }

    private static void TestStaleLegacyLinkIsDetached()
    {
        string uid1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string legacy = "{\\"Bearer\\":\\"old-token\\",\\"ExpiresAt\\":\\"2027-01-22T03:00:00Z\\",\\"LinkedUid\\":\\"" + uid1 +
            "\\",\\"DisplayName\\":\\"Kiiya2\\",\\"Email\\":\\"cagarruta62@gmail.com\\",\\"EmailVerified\\":true," +
            "\\"Nickname\\":\\"Kiiya\\",\\"FriendCode\\":\\"7874-5560-6890\\"}";
        ResetStorage(legacy);
        OpenPakAccountStatus status = OpenPakWebAccount.SignIn("cagarruta62@gmail.com", "password");
        Check(status == OpenPakAccountStatus.Ok, "legacy stale link sign-in succeeds");
        Check(OpenPakWebAccount.ActiveInfo!.AccountId == OfflineFake.AccountId2, "legacy record receives the stable account id");
        Check(string.IsNullOrEmpty(OpenPakWebAccount.LinkedUid), "mismatched friend code clears the stale profile link");
        Check(OpenPakWebAccount.ActiveNeedsFreshProfile, "a fresh profile is required after stale-link repair");
        Check(OpenPakWebAccount.StoredCount == 1, "repair reuses the existing legacy record");
    }

    private static void TestMatchingLegacyLinkIsKept()
    {
        string uid1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string legacy = "{\\"Bearer\\":\\"old-token\\",\\"ExpiresAt\\":\\"2027-01-22T03:00:00Z\\",\\"LinkedUid\\":\\"" + uid1 +
            "\\",\\"DisplayName\\":\\"Kiiya2\\",\\"Email\\":\\"cagarruta62@gmail.com\\",\\"EmailVerified\\":true," +
            "\\"Nickname\\":\\"Kiiya2\\",\\"FriendCode\\":\\"8129-9786-6399\\"}";
        ResetStorage(legacy);
        OpenPakAccountStatus status = OpenPakWebAccount.SignIn("cagarruta62@gmail.com", "password");
        Check(status == OpenPakAccountStatus.Ok, "legacy valid link sign-in succeeds");
        Check(OpenPakWebAccount.LinkedUid == uid1, "matching friend code keeps the linked profile");
        Check(!OpenPakWebAccount.ActiveNeedsFreshProfile, "valid link does not request a new profile");
    }

    private static void TestUnlinkedAccountSurvivesReload()
    {
        string uid1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string json = AccountJson("acct:" + OfflineFake.AccountId2,
            Account("token-1", OfflineFake.AccountId1, uid1, "abdel20089@gmail.com", "Kiiya") + "," +
            Account("token-2", OfflineFake.AccountId2, "", "cagarruta62@gmail.com", "Kiiya2"));
        ResetStorage(json);
        Check(OpenPakWebAccount.StoredCount == 2, "loading keeps linked and unlinked accounts");
        Check(OpenPakWebAccount.Accounts.Count == 1, "unlinked accounts stay out of the linked account list");
        Check(OpenPakWebAccount.ActiveInfo!.AccountId == OfflineFake.AccountId2, "the stored active account key is honored");
        Check(string.IsNullOrEmpty(OpenPakWebAccount.LinkedUid), "an unlinked active account stays unlinked");
    }

    private static void TestRollbackRemovesNewAccount()
    {
        string uid1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        ResetStorage(AccountJson("uid:" + uid1,
            Account("old-token", OfflineFake.AccountId1, uid1, "abdel20089@gmail.com", "Kiiya")));
        OpenPakWebAccount.SignIn("cagarruta62@gmail.com", "password");
        OpenPakWebAccount.RollbackSignIn(uid1);
        Check(OpenPakWebAccount.StoredCount == 1, "rollback removes the unlinked new account");
        Check(OpenPakWebAccount.ActiveInfo!.AccountId == OfflineFake.AccountId1, "rollback restores the previous account");
        Check(OpenPakWebAccount.LinkedUid == uid1, "rollback keeps the previous profile link");
    }

    private static void TestLinkingKeepsBothAccounts()
    {
        string uid1 = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string uid2 = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        ResetStorage(AccountJson("uid:" + uid1,
            Account("old-token", OfflineFake.AccountId1, uid1, "abdel20089@gmail.com", "Kiiya")));
        OpenPakWebAccount.SignIn("cagarruta62@gmail.com", "password");
        string error = OpenPakWebAccount.LinkCurrentUserAsync(uid2).GetAwaiter().GetResult();
        Check(string.IsNullOrEmpty(error), "linking the new profile succeeds");
        Check(OpenPakWebAccount.StoredCount == 2, "both accounts are persisted after linking");
        Check(OpenPakWebAccount.Accounts.Count == 2, "both accounts are listed after linking");
        Check(OpenPakWebAccount.LinkedUid == uid2, "the new account owns the new profile");
        Check(!OpenPakWebAccount.ActiveNeedsFreshProfile, "successful linking clears the fresh-profile flag");
        Check(OpenPakWebAccount.ActivateByProfile(uid1), "switching back to the old profile works");
        Check(OpenPakWebAccount.Accounts.Count == 2 && OpenPakWebAccount.StoredCount == 2, "switching preserves both accounts");
        Check(!OpenPakWebAccount.SetLinkedUid(uid2), "an account cannot take another account's profile");
        Check(OpenPakWebAccount.LinkedUid == uid1, "the rejected duplicate link leaves the active link untouched");
    }

    public static int Main(string[] args)
    {
        _dir = args.Length > 0 ? args[0] : Path.Combine(Path.GetTempPath(), "openpak-multi-account-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        OpenPakConfig.AccountPath = Path.Combine(_dir, "account.json");

        TestSecondAccountIsSeparate();
        TestKnownAccountsWithSameEmailStaySeparate();
        TestStaleLegacyLinkIsDetached();
        TestMatchingLegacyLinkIsKept();
        TestUnlinkedAccountSurvivesReload();
        TestRollbackRemovesNewAccount();
        TestLinkingKeepsBothAccounts();

        if (_failures > 0)
        {
            Console.Error.WriteLine(_failures + " assertion(s) failed.");
            return 1;
        }

        Console.WriteLine("Patched production OpenPakWebAccount: multi-account, stale-link, reload and rollback cases passed; no network requests.");
        return 0;
    }
}
'''

(out / 'stubs.cs').write_text(stub, encoding='utf-8')
(out / 'tests.cs').write_text(tests, encoding='utf-8')
refs = list((refpack / 'ref' / ('net' + major + '.0')).glob('*.dll'))
csc_args = ['-nologo', '-target:exe', '-nostdlib+', f'-out:"{out}/multi-account.dll"', f'"{source}"', f'"{out}/stubs.cs"', f'"{out}/tests.cs"'] + [f'-reference:"{p}"' for p in refs] + ['-langversion:preview']
(out / 'multi-account.rsp').write_text('\n'.join(csc_args), encoding='utf-8')
(out / 'multi-account.runtimeconfig.json').write_text(json.dumps({
    'runtimeOptions': {
        'tfm': 'net' + major + '.0',
        'framework': {'name': 'Microsoft.NETCore.App', 'version': runtime.name},
    }
}), encoding='utf-8')
subprocess.run([str(dotnet), str(compiler), '@' + str(out / 'multi-account.rsp')], check=True)
data_dir = out / 'data'
subprocess.run([str(dotnet), str(out / 'multi-account.dll'), str(data_dir)], check=True)
temp.cleanup()
