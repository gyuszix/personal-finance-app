using PersonalFinance.Shared;
using System.Globalization;
using PersonalFinance.Shared.DTOs;

namespace PersonalFinance.App.Services;

public class ApiService(
    IPersonalFinanceApi api, AuthTokenProvider tokenProvider, TransactionCacheService cacheService, SyncHubService syncHub)
{
    // Loads a previously persisted session on app startup. Returns false if
    // there's nothing stored - caller should send the user to the login page.
    public async Task<bool> TryRestoreSessionAsync()
    {
        if (!await tokenProvider.TryRestoreAsync()) return false;

        _ = syncHub.StartAsync();
        return true;
    }

    // Revokes the refresh token server-side (best-effort) and drops the local session
    public async Task LogoutAsync()
    {
        if (tokenProvider.RefreshToken != null)
        {
            try
            {
                await api.RevokeAsync(new RefreshTokenRequest(tokenProvider.RefreshToken));
            }
            catch (HttpRequestException)
            {
                // Offline logout is still a logout - just drop the local session
            }
        }

        await syncHub.StopAsync();
        tokenProvider.Clear();
        await cacheService.ClearAsync();
    }

    public async Task<LoginOutcome> LoginAsync(
        string email, string password, string? twoFactorCode = null, string? recoveryCode = null)
    {
        var response = await api.LoginAsync(new LoginRequest(email, password, twoFactorCode, recoveryCode));
        if (!response.IsSuccessStatusCode || response.Content == null)
        {
            // The server says *why* via a problem "code" when the password
            // was right but a second factor is missing or wrong (#117).
            var problem = response.Error is Refit.ApiException error
                ? await ProblemCodeAsync(error)
                : null;
            return problem switch
            {
                MfaProblemCodes.RequiresTwoFactor => LoginOutcome.RequiresTwoFactor,
                MfaProblemCodes.InvalidTwoFactorCode => LoginOutcome.InvalidTwoFactorCode,
                _ => LoginOutcome.Failed
            };
        }

        // A fresh sign-in may be a different user than whoever filled the
        // offline cache (e.g. after their session expired without a logout).
        await cacheService.ClearAsync();
        await tokenProvider.SetSessionAsync(response.Content.Token, response.Content.RefreshToken);

        // Not awaited - sign-in shouldn't wait on (or fail because of) the hub.
        _ = syncHub.StartAsync();
        return LoginOutcome.Success;
    }

    private static async Task<string?> ProblemCodeAsync(Refit.ApiException error)
    {
        try
        {
            if (error.Content is null) return null;
            using var json = System.Text.Json.JsonDocument.Parse(error.Content);
            return json.RootElement.TryGetProperty("code", out var code) ? code.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    // ── Categorisation rules (#124) ──────────────────────────────────────────
    public async Task<List<CategoryRuleResponse>?> GetRulesAsync() => (await api.GetRulesAsync()).Content;

    // The created rule, or the server's validation message.
    public async Task<(CategoryRuleResponse? Rule, string? Error)> CreateRuleAsync(CategoryRuleRequest request)
    {
        var response = await api.CreateRuleAsync(request);
        if (response.IsSuccessStatusCode) return (response.Content, null);
        var detail = response.Error is Refit.ApiException e ? e.Content : null;
        return (null, string.IsNullOrEmpty(detail) ? "Couldn't save the rule." : ValidationMessage(detail));
    }

    public async Task<bool> DeleteRuleAsync(int id) => (await api.DeleteRuleAsync(id)).IsSuccessStatusCode;

    private static string ValidationMessage(string problemJson)
    {
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(problemJson);
            if (json.RootElement.TryGetProperty("errors", out var errors))
                return string.Join(" ", errors.EnumerateObject().SelectMany(p => p.Value.EnumerateArray().Select(m => m.GetString())));
        }
        catch (System.Text.Json.JsonException) { }
        return "Couldn't save the rule.";
    }

    // ── Security (#117) ──────────────────────────────────────────────────────
    public async Task<MfaStatusResponse?> GetMfaStatusAsync() => (await api.GetMfaStatusAsync()).Content;

    public async Task<MfaSetupResponse?> SetupMfaAsync() => (await api.SetupMfaAsync()).Content;

    // Null when the code was wrong.
    public async Task<List<string>?> EnableMfaAsync(string code) =>
        (await api.EnableMfaAsync(new MfaCodeRequest { Code = code })).Content?.RecoveryCodes;

    public async Task<bool> DisableMfaAsync(string code) =>
        (await api.DisableMfaAsync(new MfaCodeRequest { Code = code })).IsSuccessStatusCode;

    public async Task<List<string>?> RegenerateRecoveryCodesAsync(string code) =>
        (await api.RegenerateRecoveryCodesAsync(new MfaCodeRequest { Code = code })).Content?.RecoveryCodes;

    public async Task<List<AuditEventResponse>?> GetRecentActivityAsync(int count = 20) =>
        (await api.GetAuditEventsAsync(1, count)).Content?.Items;

    public async Task<(bool Success, string? Error)> RegisterAsync(string email, string password)
    {
        var response = await api.RegisterAsync(new RegisterRequest(email, password));
        if (response.IsSuccessStatusCode)
            return (true, null);

        List<IdentityErrorDto>? errors = null;
        if (response.Error is Refit.ApiException apiException)
        {
            errors = await apiException.GetContentAsAsync<List<IdentityErrorDto>>();
        }

        var message = errors != null && errors.Count > 0
            ? string.Join(" ", errors.Select(e => e.Description))
            : "Registration failed.";

        return (false, message);
    }

    // Pass the previous page's NextCursor to continue; null starts at the top
    // (#146). Keep the same filter while following a cursor (#147).
    public async Task<CursorPage<TransactionResponse>> GetTransactionsAsync(
        string? cursor = null, int pageSize = 50, TransactionFilter? filter = null)
    {
        var f = filter ?? TransactionFilter.None;
        var response = await api.GetTransactionsAsync(cursor, pageSize, f.Category,
            f.Search, f.FromQuery, f.ToQuery, f.AccountId, f.MinAmountQuery, f.MaxAmountQuery);
        return response.Content ?? new CursorPage<TransactionResponse>();
    }

    // Used to populate the category filter with categories the user actually has transactions in
    public async Task<List<string>> GetCategoriesAsync()
    {
        var response = await api.GetCategoriesAsync();
        return response.Content ?? [];
    }

    public async Task<AccountsSummaryResponse?> GetAccountsSummaryAsync()
    {
        var response = await api.GetAccountsSummaryAsync();
        return response.Content;
    }

    // Cash flow for the month containing `month` (current month if null)
    public async Task<CashflowResponse?> GetCashflowAsync(DateTime? month = null)
    {
        var response = await api.GetCashflowAsync(month?.ToString("yyyy-MM", CultureInfo.InvariantCulture));
        return response.Content;
    }

    public async Task<string?> GetLinkTokenAsync()
    {
        var response = await api.GetLinkTokenAsync();
        return response.Content?.LinkToken;
    }

    public async Task<bool> ExchangeTokenAsync(string publicToken)
    {
        var response = await api.ExchangeTokenAsync(new ExchangeTokenRequest(publicToken));
        return response.IsSuccessStatusCode;
    }

    // Disconnects the bank behind this account - which removes every account
    // that bank connection brought in, not just this one.
    public async Task<bool> UnlinkAccountAsync(int accountId)
    {
        var response = await api.UnlinkAccountAsync(accountId);
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> SyncTransactionsAsync()
    {
        var response = await api.SyncTransactionsAsync();
        return response.IsSuccessStatusCode;
    }

    // Saved and suggested monthly limits per category (#88); null on failure.
    public async Task<List<BudgetResponse>?> GetBudgetsAsync()
    {
        var response = await api.GetBudgetsAsync();
        return response.Content;
    }

    public async Task<bool> SetBudgetAsync(string category, decimal monthlyLimit)
    {
        var response = await api.SetBudgetAsync(category, new SetBudgetBody { MonthlyLimit = monthlyLimit });
        return response.IsSuccessStatusCode;
    }

    public async Task<bool> ClearBudgetAsync(string category)
    {
        var response = await api.ClearBudgetAsync(category);
        return response.IsSuccessStatusCode;
    }
}

public enum LoginOutcome { Success, Failed, RequiresTwoFactor, InvalidTwoFactorCode }
