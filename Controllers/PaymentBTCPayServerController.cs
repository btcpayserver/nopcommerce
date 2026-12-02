using System;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web;
using Autofac.Core;
using BTCPayServer.Client;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Nop.Core;
using Nop.Core.Domain.Directory;
using Nop.Core.Domain.Payments;
using Nop.Plugin.Payments.BTCPayServer.Models;
using Nop.Plugin.Payments.BTCPayServer.Services;
using Nop.Services.Configuration;
using Nop.Services.Directory;
using Nop.Services.Localization;
using Nop.Services.Logging;
using Nop.Services.Messages;
using Nop.Services.Orders;
using Nop.Services.Security;
using Nop.Web.Framework;
using Nop.Web.Framework.Controllers;
using Nop.Web.Framework.Mvc.Filters;
using NUglify.Helpers;

namespace Nop.Plugin.Payments.BTCPayServer.Controllers
{
    [Area(AreaNames.ADMIN)]
    public class PaymentBTCPayServerController : BasePaymentController
    {
        #region Fields

        /// <summary>
        /// Maximum age (in seconds) of an automatic configuration callback token
        /// </summary>
        private const int MaxAuthorizeStateAgeSeconds = 15 * 60;

        private readonly ILocalizationService _localizationService;
        private readonly INotificationService _notificationService;
        private readonly IPermissionService _permissionService;
        private readonly ISettingService _settingService;
        private readonly IStoreContext _storeContext;
        private readonly ILogger _logger;
        private readonly LinkGenerator _linkGenerator;
        private readonly BtcPayService _btcPayService;
        private readonly PaymentSettings _paymentSettings;

        #endregion

        #region Ctor

        public PaymentBTCPayServerController(ILocalizationService localizationService,
            LinkGenerator linkGenerator,
            INotificationService notificationService,
            IPermissionService permissionService,
            ISettingService settingService,
            IStoreContext storeContext,
            ILogger logger,
            IOrderService orderService,
            PaymentSettings settings,
            IHttpClientFactory httpClientFactory)
        {
            _linkGenerator = linkGenerator;
            _localizationService = localizationService;
            _notificationService = notificationService;
            _permissionService = permissionService;
            _settingService = settingService;
            _storeContext = storeContext;
            _logger = logger;
            _paymentSettings = settings;

            _btcPayService = new BtcPayService(orderService, httpClientFactory);
        }

        #endregion

        #region Methods


        [AuthorizeAdmin]
        public async Task<IActionResult> Configure()
        {
            if (!await _permissionService.AuthorizeAsync(StandardPermission.Configuration.MANAGE_PAYMENT_METHODS))
                return AccessDeniedView();

            //load settings for a chosen store scope
            var storeScope = await _storeContext.GetActiveStoreScopeConfigurationAsync();
            var btcPaySettings = await _settingService.LoadSettingAsync<BtcPaySettings>(storeScope);

            var model = new ConfigurationModel
            {
                BtcPayUrl = btcPaySettings.BtcPayUrl.IfNullOrWhiteSpace(""),
                ApiKey = btcPaySettings.ApiKey.IfNullOrWhiteSpace(""),
                BtcPayStoreID = btcPaySettings.BtcPayStoreID.IfNullOrWhiteSpace(""),
                WebHookSecret = btcPaySettings.WebHookSecret.IfNullOrWhiteSpace(""),
                AdditionalFee = btcPaySettings.AdditionalFee,
                AdditionalFeePercentage = btcPaySettings.AdditionalFeePercentage,
                ActiveStoreScopeConfiguration = storeScope
            };

            #if NET10_0_OR_GREATER
            var myStore = await _storeContext.GetCurrentStoreAsync();
#else
            var myStore = _storeContext.GetCurrentStore();
#endif
            ViewBag.UrlWebHook = new Uri(new Uri(myStore.Url),
                _linkGenerator.GetPathByAction("Process", "WebHookBtcPay"));

            return View("~/Plugins/Payments.BTCPayServer/Views/Configure.cshtml", model);
        }

        #if NET10_0_OR_GREATER
        private async Task<string?> GetRedirectUri(BtcPaySettings btcPaySettings)
#else
        private string? GetRedirectUri(BtcPaySettings btcPaySettings)
#endif
        {
            if (string.IsNullOrEmpty(btcPaySettings?.BtcPayUrl) ||
                !Uri.TryCreate(btcPaySettings?.BtcPayUrl, UriKind.Absolute, out var btcpayUri))
            {
                return null;
            }

            #if NET10_0_OR_GREATER
            var myStore = await _storeContext.GetCurrentStoreAsync();
#else
            var myStore = _storeContext.GetCurrentStore();
#endif
            //var adminUrl = new Uri(new Uri(myStore.Url),
            //    _linkGenerator.GetPathByAction(HttpContext, "GetAutomaticApiKeyConfig", "PaymentBTCPayServer",
            //        new { ssid = myStore.Id, btcpayuri = btcpayUri }));
            // the callback deliberately carries the state as its ONLY query
            // parameter: a nested query inside the authorize redirect does not
            // survive BTCPay's login round-trip (one decode level is lost,
            // which splits the callback at "&" and drops the extra parameters).
            // A plain hex state has no separators and survives; ssid defaults
            // to the current store and the BTCPay URL is already persisted by
            // the Configure POST, so neither needs to travel in the callback.
            var adminUrl = new Uri(new Uri("https://" + Request.Host.Value),
                _linkGenerator.GetPathByAction(HttpContext, "GetAutomaticApiKeyConfig", "PaymentBTCPayServer",
                    new { state = btcPaySettings.AuthorizeState }));


            var uri = BTCPayServerClient.GenerateAuthorizeUri(btcpayUri,
                new[]
                {
                    Policies.CanCreateInvoice, // create invoices for payment
                    Policies.CanViewInvoices, // fetch created invoices to check status
                    Policies.CanModifyInvoices, // able to mark an invoice invalid in case merchant wants to void the order
                    Policies.CanModifyWebhooks, // able to create the webhook required automatically
                    Policies.CanViewStoreSettings, // able to fetch rates
                    Policies.CanCreateNonApprovedPullPayments // able to create refunds
                },
                true, true, ($"NopCommerce{myStore.Id}", adminUrl));
            return uri + $"&applicationName={HttpUtility.UrlEncode(myStore.Name)}";
        }


        // antiforgery validation is enforced here explicitly (and not at class
        // level): on .NET 9 a class-level [AutoValidateAntiforgeryToken] takes
        // precedence over the action-level [IgnoreAntiforgeryToken] of the
        // BTCPay callback below and rejects the server-to-server POST
        [HttpPost]
        [AutoValidateAntiforgeryToken]
        [AuthorizeAdmin]
        public async Task<IActionResult> Configure(ConfigurationModel model, string command = null)
        {
            if (!await _permissionService.AuthorizeAsync(StandardPermission.Configuration.MANAGE_PAYMENT_METHODS))
                return AccessDeniedView();

            //load settings for a chosen store scope
            var storeScope = await _storeContext.GetActiveStoreScopeConfigurationAsync();
            var settings = await _settingService.LoadSettingAsync<BtcPaySettings>(storeScope);

            if (command == "delete")
            {
                settings.ApiKey = "";
                settings.BtcPayStoreID = "";
                settings.WebHookSecret = "";
                settings.BtcPayUrl = "";
                settings.AuthorizeState = null;
                settings.AuthorizeStateIssuedAtUtc = 0;
                await _settingService.SaveSettingAsync<BtcPaySettings>(settings);
                ModelState.Clear();

                _paymentSettings.ActivePaymentMethodSystemNames.Remove("Payments.BTCPayServer");

                _notificationService.SuccessNotification("Settings cleared and payment method deactivated");
                return await Configure();
            }

            if (command == "activate" && model.IsConfigured())
            {
                _paymentSettings.ActivePaymentMethodSystemNames.Add("Payments.BTCPayServer");

                await _settingService.SaveSettingAsync<PaymentSettings>(_paymentSettings);

                _notificationService.SuccessNotification("Payment method activated");
            }

            if (command == "getautomaticapikeyconfig")
            {
                settings.BtcPayUrl = model.BtcPayUrl;

                // a fresh one-time token is issued for every automatic
                // configuration attempt; the BTCPay callback is only accepted
                // while it presents this token and only within a short window
                settings.AuthorizeState = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                settings.AuthorizeStateIssuedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                await _settingService.SaveSettingAsync<BtcPaySettings>(settings);

                #if NET10_0_OR_GREATER
                string? result = await GetRedirectUri(settings);
#else
                string? result = GetRedirectUri(settings);
#endif
                if (result != null)
                {
                    return Redirect(result);
                }

                _notificationService.ErrorNotification("Cannot generate automatic configuration URL. Please check your BTCPay URL.");
                return await Configure();
            }

            if (!ModelState.IsValid){
                _notificationService.ErrorNotification("Incorrect data");
                return await Configure();
            }

            //save settings
            settings.BtcPayUrl = model.BtcPayUrl.Trim();
            settings.ApiKey = model.ApiKey?.Trim();
            settings.BtcPayStoreID = model.BtcPayStoreID?.Trim();
            settings.WebHookSecret = model.WebHookSecret?.Trim();
            settings.AdditionalFee = model.AdditionalFee;
            settings.AdditionalFeePercentage = model.AdditionalFeePercentage;

            /* We do not clear cache after each setting update.
             * This behavior can increase performance because cached settings will not be cleared 
             * and loaded from database after each update */

            await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.BtcPayUrl, model.OverrideForStore, storeScope, false);
            await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.ApiKey, model.OverrideForStore, storeScope, false);
            await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.BtcPayStoreID, model.OverrideForStore, storeScope, false);
            await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.WebHookSecret, model.OverrideForStore, storeScope, false);
            await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.AdditionalFee, model.OverrideForStore, storeScope, false);
            await _settingService.SaveSettingOverridablePerStoreAsync(settings, x => x.AdditionalFeePercentage, model.OverrideForStore, storeScope, false);

            //now clear settings cache
            await _settingService.ClearCacheAsync();

            _notificationService.SuccessNotification(await _localizationService.GetResourceAsync("Admin.Plugins.Saved"));

            return await Configure();
        }

        // called back by the BTCPay server after the admin authorized the API
        // key; no antiforgery token can be sent by a server-to-server POST, so
        // the request is protected by the one-time state token instead
        [HttpPost]
        public async Task<IActionResult> GetAutomaticApiKeyConfig()
        {
            #if NET10_0_OR_GREATER
            var myStore = await _storeContext.GetCurrentStoreAsync();
#else
            var myStore = _storeContext.GetCurrentStore();
#endif

            Request.Query.TryGetValue("ssid", out var ssidx);
            var ssid = int.Parse(ssidx.FirstOrDefault() ?? myStore.Id.ToString());
            if (ssid != myStore.Id)
            {
                return NotFound();
            }

            var storeScope = await _storeContext.GetActiveStoreScopeConfigurationAsync();
            var settings = await _settingService.LoadSettingAsync<BtcPaySettings>(storeScope);

            // the callback is protected by the one-time token that was issued
            // to the admin when the automatic configuration was started
            Request.Query.TryGetValue("state", out var statex);
            var state = statex.FirstOrDefault() ?? string.Empty;
            if (!StateTokenMatches(state, settings.AuthorizeState))
            {
                return NotFound();
            }

            // the token expires quickly so that an abandoned setup does not
            // leave an indefinitely reusable callback
            var stateAgeSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - settings.AuthorizeStateIssuedAtUtc;
            if (settings.AuthorizeStateIssuedAtUtc <= 0 || stateAgeSeconds is < 0 or > MaxAuthorizeStateAgeSeconds)
            {
                return NotFound();
            }

            // the token is consumed before any provider I/O; a replayed
            // callback is rejected from this point on
            settings.AuthorizeState = null;
            settings.AuthorizeStateIssuedAtUtc = 0;
            await _settingService.SaveSettingAsync<BtcPaySettings>(settings);

            try
            {
                Request.Form.TryGetValue("apiKey", out var apiKey);
                Request.Form.TryGetValue("permissions[]", out var permissions);
                Permission.TryParse(permissions.FirstOrDefault(), out var permission);

                settings.ApiKey = apiKey;
                settings.BtcPayStoreID = permission.Scope;
                try
                {
                    if (permission.Scope is null)
                    {
                        settings.BtcPayStoreID = await _btcPayService.GetStoreId(settings);
                    }

                    if (string.IsNullOrEmpty(settings.WebHookSecret))
                    {
                        var webhookUrl = new Uri(new Uri(myStore.Url),
                            _linkGenerator.GetPathByAction("Process", "WebHookBtcPay"));
                        settings.WebHookSecret = await _btcPayService.CreateWebHook(settings, webhookUrl.ToString());
                    }
                }
                catch
                {
                }

                // the token was already consumed at callback entry

                if (string.IsNullOrEmpty(settings.ApiKey) || string.IsNullOrEmpty(settings.BtcPayStoreID))
                {
                    await _settingService.SaveSettingAsync<BtcPaySettings>(settings);

                    _notificationService.ErrorNotification("Automatic configuration failed: the BTCPay server did not return a valid API key and store. The payment method was not activated.");
                }
                else
                {
                    _paymentSettings.ActivePaymentMethodSystemNames.Add("Payments.BTCPayServer");

                    await _settingService.SaveSettingAsync<PaymentSettings>(_paymentSettings);
                    await _settingService.SaveSettingAsync<BtcPaySettings>(settings);

                    _notificationService.SuccessNotification("Settings automatically configured and payment method activated.");

                    if (string.IsNullOrEmpty(settings.WebHookSecret))
                    {
                        _notificationService.ErrorNotification("The webhook could not be created automatically. Payment status updates may be delayed until a webhook secret is configured.");
                    }
                }


            }
            catch (Exception ex)
            {
                await _logger.ErrorAsync(ex.Message, ex);

            }
            return RedirectToAction(nameof(Configure));

        }

        private static bool StateTokenMatches(string provided, string? expected)
        {
            if (string.IsNullOrEmpty(expected))
                return false;

            var providedBytes = Encoding.UTF8.GetBytes(provided);
            var expectedBytes = Encoding.UTF8.GetBytes(expected);

            return providedBytes.Length == expectedBytes.Length &&
                CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
        }

        #endregion


    }
}