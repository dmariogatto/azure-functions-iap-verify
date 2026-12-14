using Iap.Verify.Models;
using Iap.Verify.Tables;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using FromBodyAttribute = Microsoft.Azure.Functions.Worker.Http.FromBodyAttribute;

namespace Iap.Verify
{
    public class AppleVerifyTransaction : Apple
    {
        private const string AppleProductionUrl = "https://api.storekit.apple.com/inApps/v1/transactions/{0}";
        private const string AppleTestUrl = "https://api.storekit-sandbox.apple.com/inApps/v1/transactions/{0}";
        private const string ValidatorRoute = "v2/Apple";

        private static readonly IMemoryCache Cache = new MemoryCache(new MemoryCacheOptions());

        private readonly ILogger _logger;

        private readonly AppleStoreOptions _storeKeyOptions;

        private readonly HttpClient _httpClient;
        private readonly JsonSerializerOptions _jsonSerializerOptions;
        private readonly JwtSecurityTokenHandler _jwtHandler;
        private readonly X509Certificate2 _appleRootCertificate;
        private readonly int _graceDays;

        public AppleVerifyTransaction(
            IOptions<IapOptions> iapOptions,
            IOptions<AppleStoreOptions> storeKeyOptions,
            IHttpClientFactory httpClientFactory,
            IVerificationRepository verificationRepository,
            ILoggerFactory loggerFactory) : base(verificationRepository)
        {
            _logger = loggerFactory.CreateLogger<AppleVerifyTransaction>();

            _graceDays = iapOptions.Value.GraceDays;
            _storeKeyOptions = storeKeyOptions.Value;

            _httpClient = httpClientFactory.CreateClient();

            _jsonSerializerOptions = new JsonSerializerOptions(new JsonSerializerOptions()
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            });

            _jwtHandler = new JwtSecurityTokenHandler();

            var appleRootBytes = Convert.FromBase64String(storeKeyOptions.Value.AppleRootG3Base64);
            _appleRootCertificate = X509CertificateLoader.LoadCertificate(appleRootBytes);
        }

        [Function(nameof(AppleVerifyTransaction))]
        public async Task<IActionResult> Run(
            [HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = ValidatorRoute)] HttpRequest req,
            [FromBody] Receipt receipt,
            CancellationToken cancellationToken)
        {
            var result = default(ValidationResult);

            if (receipt?.IsValid() == true)
            {
                var url = string.Format(AppleProductionUrl, Uri.EscapeDataString(receipt.TransactionId));
                var jwt = GetCachedAppStoreJwt(receipt.BundleId);

                var storeKitResponse = await GetTransactionAsync(url, jwt, _logger, cancellationToken);
                if (string.IsNullOrEmpty(storeKitResponse?.SignedTransactionInfo))
                {
                    _logger.LogInformation("Attempting sandbox purchase, calling test environment...");
                    url = string.Format(AppleTestUrl, Uri.EscapeDataString(receipt.TransactionId));
                    storeKitResponse = await GetTransactionAsync(url, jwt, _logger, cancellationToken);
                }

                if (!string.IsNullOrEmpty(storeKitResponse?.SignedTransactionInfo))
                {
                    var transactionInfo = VerifyAndDecodeTransaction(storeKitResponse.SignedTransactionInfo);
                    result = ValidateTransaction(receipt, transactionInfo, storeKitResponse.SignedTransactionInfo, _logger);
                }
                else
                {
                    result = new ValidationResult(false, $"Invalid {nameof(Receipt)}");
                }
            }
            else
            {
                result = new ValidationResult(false, $"Invalid {nameof(Receipt)}");
            }

            return await LogVerificationResultAsync(ValidatorRoute, receipt, result, _logger, cancellationToken)
                ? new JsonResult(result.ValidatedReceipt)
                : new BadRequestResult();
        }

        private async Task<StoreKitTransactionResponse> GetTransactionAsync(string url, string jwt, ILogger log, CancellationToken cancellationToken)
        {
            var storeKitResponse = default(StoreKitTransactionResponse);

            try
            {
                var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

                using var response = await _httpClient.SendAsync(request, cancellationToken);
                response.EnsureSuccessStatusCode();

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);

                storeKitResponse = await JsonSerializer.DeserializeAsync<StoreKitTransactionResponse>(stream, options: _jsonSerializerOptions, cancellationToken: cancellationToken);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Failed to parse StoreKitTransactionResponse: {Message}", ex.Message);
            }

            return storeKitResponse;
        }

        private ValidationResult ValidateTransaction(Receipt receipt, StoreKitTransactionInfo transactionInfo, string signedTransactionInfo, ILogger log)
        {
            var result = default(ValidationResult);

            try
            {
                receipt.Environment = string.Equals(transactionInfo.Environment, Production, StringComparison.OrdinalIgnoreCase)
                    ? EnvironmentType.Production
                    : EnvironmentType.Test;

                if (!string.Equals(transactionInfo.TransactionId, receipt.TransactionId, StringComparison.Ordinal))
                {
                    result = new ValidationResult(false, $"transaction id '{receipt.TransactionId}' does not match '{transactionInfo.TransactionId}'");
                }
                else if (!string.Equals(transactionInfo.ProductId, receipt.ProductId, StringComparison.Ordinal))
                {
                    result = new ValidationResult(false, $"product id '{receipt.ProductId}' does not match '{transactionInfo.ProductId}'");
                }
                else if (!string.Equals(transactionInfo.BundleId, receipt.BundleId, StringComparison.Ordinal))
                {
                    result = new ValidationResult(false, $"bundle id '{receipt.BundleId}' does not match '{transactionInfo.BundleId}'");
                }
                else
                {
                    var utcNow = DateTime.UtcNow;

                    var purchaseDateUtc = DateTime.UnixEpoch.AddMilliseconds(transactionInfo.PurchaseDate);
                    var expiresDateUtc = transactionInfo.ExpiresDate.HasValue
                        ? DateTime.UnixEpoch.AddMilliseconds(transactionInfo.ExpiresDate.Value)
                        : (DateTime?)null;
                    var cancellationDateUtc = transactionInfo.RevocationDate.HasValue
                        ? DateTime.UnixEpoch.AddMilliseconds(transactionInfo.RevocationDate.Value)
                        : (DateTime?)null;
                    var graceDays = _graceDays;

                    var msg = string.Empty;

                    if (cancellationDateUtc.HasValue)
                    {
                        msg = "App Store refunded a transaction or revoked it from family sharing";
                        expiresDateUtc = cancellationDateUtc;
                        graceDays = 0;
                    }

                    result = new ValidationResult(true, msg)
                    {
                        ValidatedReceipt = new ValidatedReceipt()
                        {
                            BundleId = receipt.BundleId,
                            ProductId = receipt.ProductId,
                            TransactionId = transactionInfo.TransactionId,
                            OriginalTransactionId = transactionInfo.OriginalTransactionId,
                            PurchaseDateUtc = purchaseDateUtc,
                            ExpiryUtc = expiresDateUtc,
                            ServerUtc = utcNow,
                            GraceDays = expiresDateUtc.HasValue
                                        ? graceDays
                                        : null,
                            IsExpired = expiresDateUtc.HasValue &&
                                        expiresDateUtc.Value.AddDays(graceDays) <= utcNow,
                            IsSuspended = false,
                            Token = signedTransactionInfo
                        }
                    };
                }
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Failed to validate transaction: {Message}", ex.Message);
                result = new ValidationResult(false, ex.Message);
            }

            return result;
        }

        private StoreKitTransactionInfo VerifyAndDecodeTransaction(string jws)
        {
            const string x5cHeaderKey = "x5c";

            var parts = jws.Split('.');
            if (parts.Length != 3 || string.IsNullOrWhiteSpace(parts[1]))
                throw new SecurityTokenValidationException("Invalid Apple JWS.");

            var jwt = _jwtHandler.ReadJwtToken(jws);
            if (jwt.Header.Alg != SecurityAlgorithms.EcdsaSha256 || !jwt.Header.ContainsKey(x5cHeaderKey))
                throw new SecurityTokenValidationException("Invalid Apple JWS header.");

            var x5c = (jwt.Header[x5cHeaderKey] as IEnumerable<object>)?
                .OfType<string>()
                .ToArray();

            if (x5c is null || x5c.Length < 2)
                throw new SecurityTokenValidationException("Invalid Apple certificate chain.");

            var certificates = x5c
                .Select(i => X509CertificateLoader.LoadCertificate(Convert.FromBase64String(i)))
                .ToArray();

            try
            {
                var leaf = certificates[0];

                // Validate the certificate chain against Apple's trusted root.
                using (var chain = new X509Chain())
                {
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(_appleRootCertificate);
                    chain.ChainPolicy.VerificationTime = DateTime.UtcNow;
                    chain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.Online;

                    foreach (var intermediate in certificates.Skip(1))
                        chain.ChainPolicy.ExtraStore.Add(intermediate);

                    if (!chain.Build(leaf))
                    {
                        var errors = string.Join("; ", chain.ChainStatus.Select(x =>
                            $"{x.Status}: {x.StatusInformation.Trim()}"));

                        throw new SecurityTokenInvalidSigningKeyException(
                            $"Apple certificate chain validation failed: {errors}");
                    }
                }

                // Verify the JWS signature using the trusted leaf certificate.
                using var publicKey = leaf.GetECDsaPublicKey()
                    ?? throw new SecurityTokenValidationException("Invalid Apple signing key.");

                _jwtHandler.ValidateToken(jws, new TokenValidationParameters
                {
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new ECDsaSecurityKey(publicKey),
                    ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
                    ValidateIssuer = false,
                    ValidateAudience = false,
                    ValidateLifetime = false
                }, out _);

                // Decode the payload only after successful validation.
                var payload = Base64UrlEncoder.DecodeBytes(parts[1]);

                var transactionInfo = JsonSerializer.Deserialize<StoreKitTransactionInfo>(payload, _jsonSerializerOptions);
                return transactionInfo ?? throw new SecurityTokenValidationException("Invalid Apple transaction payload.");
            }
            finally
            {
                foreach (var certificate in certificates)
                    certificate.Dispose();
            }
        }

        private string GetAppStoreJwt(string bundleId)
        {
            var issuedAt = DateTime.UtcNow.AddSeconds(-5);

            var claims = new List<Claim>()
            {
                new Claim("bid", bundleId),
                new Claim("iat", EpochTime.GetIntDate(issuedAt).ToString(CultureInfo.InvariantCulture), ClaimValueTypes.Integer64),
            };

            using var algorithm = ECDsa.Create();
            algorithm.ImportPkcs8PrivateKey(Convert.FromBase64String(_storeKeyOptions.PrivateKey), out var _);
            var key = new ECDsaSecurityKey(algorithm) { KeyId = _storeKeyOptions.KeyId };
            var cred = new SigningCredentials(key, SecurityAlgorithms.EcdsaSha256)
            {
                CryptoProviderFactory = new CryptoProviderFactory() { CacheSignatureProviders = false }
            };

            var token = new JwtSecurityToken(
                _storeKeyOptions.IssuerId,
                "appstoreconnect-v1",
                claims: claims,
                expires: issuedAt.AddMinutes(20),
                signingCredentials: cred);

            var jwt = _jwtHandler.WriteToken(token);
            return jwt;
        }

        private string GetCachedAppStoreJwt(string bundleId)
        {
            var key = $"{nameof(AppleVerifyTransaction)}_{bundleId}";

            if (Cache.TryGetValue<string>(key, out var jwt))
                return jwt;

            jwt = GetAppStoreJwt(bundleId);
            Cache.Set(key, jwt, DateTimeOffset.UtcNow.AddMinutes(15));

            return jwt;
        }
    }
}
