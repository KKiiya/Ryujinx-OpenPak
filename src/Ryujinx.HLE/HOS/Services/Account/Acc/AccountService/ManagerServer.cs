using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Ryujinx.Common.Configuration;
using Ryujinx.Common.Logging;
using Ryujinx.HLE.HOS.Kernel.Threading;
using Ryujinx.HLE.HOS.Services.Account.Acc.AsyncContext;
using Ryujinx.OpenPak;
using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ryujinx.HLE.HOS.Services.Account.Acc.AccountService
{
    class ManagerServer
    {
        private readonly UserId _userId;

        private byte[] _cachedTokenData;
        private DateTime _cachedTokenExpiry;
        private string _cachedSourceToken = string.Empty;
        private string _cachedVersion;
        private ulong _cachedProgramId;

        // Locally signed fallback used only when OpenPak is disabled or unreachable.
        private static readonly RSA _fallbackRsa = RSA.Create(2048);

        public ManagerServer(UserId userId)
        {
            _userId = userId;
        }

        private string Uid => _userId.ToString();

        private bool IsBoundOpenPakProfile
        {
            get
            {
                if (!OpenPakNetwork.Enabled || !OpenPakAccount.IsLinked || OpenPakAccount.OnlineBlocked)
                {
                    return false;
                }

                string bound = OpenPakAccount.ProfileUserId;
                return string.IsNullOrEmpty(bound) || string.Equals(_userId.ToString(), bound, StringComparison.OrdinalIgnoreCase);
            }
        }

        private long NetworkServiceAccountIdFor(ServiceCtx context)
        {
            if (OpenPakNetwork.Enabled && IsBoundOpenPakProfile)
            {
                ulong id = OpenPakSession.NetworkServiceAccountId(Uid);
                if (id != 0)
                {
                    return (long)id;
                }
            }

            return 0xcafe;
        }

        private static string GenerateFallbackIdToken(string installedVersion, ulong programId)
        {
            RSAParameters parameters = _fallbackRsa.ExportParameters(true);
            RsaSecurityKey secKey = new(parameters);
            SigningCredentials credentials = new(secKey, SecurityAlgorithms.RsaSha256)
            {
                Key = { KeyId = "local-offline-key" },
            };

            byte[] rawUserId = new byte[0x10];
            RandomNumberGenerator.Fill(rawUserId);
            byte[] deviceId = new byte[0x10];
            RandomNumberGenerator.Fill(deviceId);
            byte[] deviceAccountId = new byte[0x10];
            RandomNumberGenerator.Fill(deviceAccountId);

            Dictionary<string, object> claims = new()
            {
                { "jku", "https://e0d67c509fb203858ebcb2fe3f88c2aa.baas.nintendo.com/1.0.0/certificates" },
                { "jti", Guid.NewGuid().ToString() },
                { "di", Convert.ToHexString(deviceId).ToLowerInvariant() },
                { "sn", "XAW10000000000" },
                { "bs:did", Convert.ToHexString(deviceAccountId).ToLowerInvariant() },
                { "hm", false },
            };

            if (programId == 0x0100A3D008C5C000 || programId == 0x0100559011740000)
            {
                claims["app_id"] = programId.ToString("X16");
            }

            if (!string.IsNullOrEmpty(installedVersion))
            {
                claims["tv"] = installedVersion;
            }

            SecurityTokenDescriptor descriptor = new()
            {
                Subject = new ClaimsIdentity([new Claim(JwtRegisteredClaimNames.Sub, Convert.ToHexString(rawUserId).ToLowerInvariant())]),
                SigningCredentials = credentials,
                Audience = "ed9e2f05d286f7b8",
                Issuer = "https://e0d67c509fb203858ebcb2fe3f88c2aa.baas.nintendo.com",
                TokenType = "id_token",
                IssuedAt = DateTime.UtcNow,
                Expires = DateTime.UtcNow + TimeSpan.FromHours(3),
                Claims = claims,
            };

            return new JsonWebTokenHandler().CreateToken(descriptor);
        }

        private void BindRunningApplication(ServiceCtx context)
        {
            ulong programId = context.Device.Processes.ActiveApplication?.ProgramId ?? 0;
            if (programId != 0)
            {
                string version = context.Device.Processes.ActiveApplication?.DisplayVersion ?? string.Empty;
                OpenPakSession.SetApplication(programId.ToString("x16"), version);
            }
        }

        public ResultCode CheckAvailability(ServiceCtx context)
        {
            return ResultCode.Success;
        }

        public ResultCode GetAccountId(ServiceCtx context)
        {
            context.ResponseData.Write(NetworkServiceAccountIdFor(context));
            return ResultCode.Success;
        }

        public ResultCode EnsureIdTokenCacheAsync(ServiceCtx context, out IAsyncContext asyncContext)
        {
            BindRunningApplication(context);
            KEvent asyncEvent = new(context.Device.System.KernelContext);
            AsyncExecution asyncExecution = new(asyncEvent);
            asyncExecution.Initialize(30000, EnsureIdTokenCacheAsyncImpl);
            asyncContext = new IAsyncContext(asyncExecution);
            return ResultCode.Success;
        }

        private async Task EnsureIdTokenCacheAsyncImpl(CancellationToken token)
        {
            if (!OpenPakNetwork.Enabled || !IsBoundOpenPakProfile)
            {
                await Task.CompletedTask;
                return;
            }

            string uid = Uid;
            bool ok = await OpenPakSession.EnsureAsync(uid);
            if (!ok)
            {
                Logger.Warning?.Print(LogClass.ServiceAcc, "[OpenPak] account: sign-in did not complete; the title receives the offline answer");
            }
        }

        public ResultCode LoadIdTokenCache(ServiceCtx context)
        {
            ulong bufferPosition = context.Request.ReceiveBuff[0].Position;
            ulong bufferSize = context.Request.ReceiveBuff[0].Size;

            string uid = Uid;
            string token = OpenPakNetwork.Enabled && IsBoundOpenPakProfile ? OpenPakSession.IdToken(uid) : string.Empty;
            bool fallback = string.IsNullOrEmpty(token) && (!OpenPakNetwork.Enabled || !OpenPakAccount.IsLinked || OpenPakAccount.OnlineBlocked);
            if (fallback)
            {
                token = GenerateFallbackIdToken(string.Empty, 0);
            }

            if (string.IsNullOrEmpty(token))
            {
                byte[] zeros = new byte[Math.Min(0x100UL, bufferSize)];
                if (zeros.Length > 0)
                {
                    context.Memory.Write(bufferPosition, zeros);
                }

                context.ResponseData.Write((uint)zeros.Length);
                return ResultCode.Success;
            }

            byte[] tokenData = Encoding.ASCII.GetBytes(token);
            if (tokenData.Length > 0 && bufferSize <= (ulong)tokenData.Length)
            {
                Logger.Warning?.Print(LogClass.ServiceAcc, $"[OpenPak] id_token is {tokenData.Length} bytes, guest buffer is {bufferSize}");
                return ResultCode.InvalidIdTokenCacheBufferSize;
            }

            byte[] output = new byte[bufferSize];
            tokenData.CopyTo(output, 0);
            if (bufferPosition != 0 && bufferSize > 0)
            {
                context.Memory.Write(bufferPosition, output);
            }

            context.ResponseData.Write((uint)tokenData.Length);
            return ResultCode.Success;
        }

        public byte[] GetIdToken(ServiceCtx context)
        {
            ulong programId = context.Device.Processes.ActiveApplication?.ProgramId ?? 0;
            string installedVersion = context.Device.Processes.ActiveApplication?.DisplayVersion ?? string.Empty;
            return GetIdTokenData(installedVersion, programId);
        }

        private byte[] GetIdTokenData(string installedVersion, ulong programId)
        {
            string uid = Uid;
            string sourceToken = OpenPakNetwork.Enabled && IsBoundOpenPakProfile ? OpenPakSession.IdToken(uid) : string.Empty;
            if (!string.IsNullOrEmpty(sourceToken))
            {
                if (_cachedTokenData == null || _cachedSourceToken != sourceToken ||
                    installedVersion != _cachedVersion || programId != _cachedProgramId)
                {
                    _cachedSourceToken = sourceToken;
                    _cachedVersion = installedVersion;
                    _cachedProgramId = programId;
                    _cachedTokenData = Encoding.ASCII.GetBytes(sourceToken);
                }

                return _cachedTokenData;
            }

            if (_cachedTokenData == null || DateTime.UtcNow > _cachedTokenExpiry ||
                installedVersion != _cachedVersion || programId != _cachedProgramId)
            {
                _cachedTokenExpiry = DateTime.UtcNow + TimeSpan.FromHours(3);
                _cachedVersion = installedVersion;
                _cachedProgramId = programId;
                _cachedSourceToken = string.Empty;
                _cachedTokenData = Encoding.ASCII.GetBytes(GenerateFallbackIdToken(installedVersion, programId));
            }

            return _cachedTokenData;
        }

        public ResultCode CreateAuthorizationRequest(ServiceCtx context, out IAuthorizationRequest authorizationRequest)
        {
            (ulong parametersPosition, ulong parametersSize) = context.Request.GetBufferType0x21();
            byte[] parameters = new byte[parametersSize];
            context.Memory.Read(parametersPosition, parameters);
            authorizationRequest = new IAuthorizationRequest(this, parameters, parametersPosition);
            return ResultCode.Success;
        }

        public ResultCode GetNintendoAccountUserResourceCacheForApplication(ServiceCtx context)
        {
            ResultCode result = CachedAccountInfo.PrepareResponse(context.Request, context.Response,
                context.OutputPointerBufferAddress, context.OutputPointerBufferSize);
            if (result != ResultCode.Success)
            {
                Logger.Warning?.Print(LogClass.ServiceAcc, "[OpenPak account cache] Invalid output buffers.");
                return result;
            }

            string uid = Uid;
            string country = OpenPakNetwork.Enabled && IsBoundOpenPakProfile ? OpenPakSession.Country(uid) : string.Empty;
            string birthday = OpenPakNetwork.Enabled && IsBoundOpenPakProfile ? OpenPakSession.Birthday(uid) : string.Empty;
            context.Memory.Write(context.OutputPointerBufferAddress, CachedAccountInfo.Create(country, birthday));
            if (context.Request.ReceiveBuff.Count > 0)
            {
                var resource = context.Request.ReceiveBuff[0];
                context.Memory.Fill(resource.Position, resource.Size, 0);
            }

            context.ResponseData.Write(NetworkServiceAccountIdFor(context));
            Logger.Info?.Print(LogClass.ServiceAcc,
                $"[OpenPak account cache] Returned 0x68-byte user base; country {(country.Length == 2 ? "set" : "empty")}.");
            return ResultCode.Success;
        }

        public ResultCode StoreOpenContext(ServiceCtx context)
        {
            context.Device.System.AccountManager.StoreOpenedUsers();
            return ResultCode.Success;
        }

        public ResultCode LoadNetworkServiceLicenseKindAsync(ServiceCtx context, out IAsyncNetworkServiceLicenseKindContext asyncContext)
        {
            KEvent asyncEvent = new(context.Device.System.KernelContext);
            AsyncExecution asyncExecution = new(asyncEvent);
            asyncExecution.Initialize(1000, _ => Task.CompletedTask);
            asyncContext = new IAsyncNetworkServiceLicenseKindContext(asyncExecution, NetworkServiceLicenseKind.Subscribed);
            return ResultCode.Success;
        }
    }
}
