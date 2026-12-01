using PersonalFinance.Shared.DTOs;
using Refit;

namespace PersonalFinance.App.Services;

public interface IPersonalFinanceApi
{
    [Post("/api/v1/auth/login")]
    Task<ApiResponse<TokenResponse>> LoginAsync([Body] LoginRequest request);

    [Post("/api/v1/auth/register")]
    Task<IApiResponse> RegisterAsync([Body] RegisterRequest request);

    [Get("/api/v1/auth/mfa")]
    Task<ApiResponse<MfaStatusResponse>> GetMfaStatusAsync();

    [Post("/api/v1/auth/mfa/setup")]
    Task<ApiResponse<MfaSetupResponse>> SetupMfaAsync();

    [Post("/api/v1/auth/mfa/enable")]
    Task<ApiResponse<MfaRecoveryCodesResponse>> EnableMfaAsync([Body] MfaCodeRequest request);

    [Post("/api/v1/auth/mfa/disable")]
    Task<IApiResponse> DisableMfaAsync([Body] MfaCodeRequest request);

    [Post("/api/v1/auth/mfa/recovery-codes")]
    Task<ApiResponse<MfaRecoveryCodesResponse>> RegenerateRecoveryCodesAsync([Body] MfaCodeRequest request);

    [Get("/api/v1/audit")]
    Task<ApiResponse<PagedResult<AuditEventResponse>>> GetAuditEventsAsync([Query] int page, [Query] int pageSize);

    [Get("/api/v1/rules")]
    Task<ApiResponse<List<CategoryRuleResponse>>> GetRulesAsync();

    [Post("/api/v1/rules")]
    Task<ApiResponse<CategoryRuleResponse>> CreateRuleAsync([Body] CategoryRuleRequest request);

    [Delete("/api/v1/rules/{id}")]
    Task<IApiResponse> DeleteRuleAsync(int id);

    [Post("/api/v1/auth/refresh")]
    Task<ApiResponse<TokenResponse>> RefreshAsync([Body] RefreshTokenRequest request);

    [Post("/api/v1/auth/revoke")]
    Task<IApiResponse> RevokeAsync([Body] RefreshTokenRequest request);

    [Get("/api/v1/transactions")]
    // Dates and amounts are passed pre-formatted (TransactionFilter's *Query
    // properties) so the device locale can't change them. Nulls are omitted.
    Task<ApiResponse<CursorPage<TransactionResponse>>> GetTransactionsAsync(
        [Query] string? cursor, [Query] int pageSize, [Query] string? category,
        [Query] string? q = null, [Query] string? from = null, [Query] string? to = null,
        [Query] int? accountId = null, [Query] string? minAmount = null, [Query] string? maxAmount = null);

    [Get("/api/v1/transactions/summary")]
    Task<ApiResponse<List<TransactionSummaryResponse>>> GetTransactionSummaryAsync();

    [Get("/api/v1/accounts/summary")]
    Task<ApiResponse<AccountsSummaryResponse>> GetAccountsSummaryAsync();

    [Get("/api/v1/transactions/categories")]
    Task<ApiResponse<List<string>>> GetCategoriesAsync();

    // month is "yyyy-MM"; null means the current month
    [Get("/api/v1/transactions/cashflow")]
    Task<ApiResponse<CashflowResponse>> GetCashflowAsync([Query] string? month);

    [Get("/api/v1/plaid/link-token")]
    Task<ApiResponse<LinkTokenResponse>> GetLinkTokenAsync();

    [Post("/api/v1/plaid/exchange-token")]
    Task<IApiResponse> ExchangeTokenAsync([Body] ExchangeTokenRequest request);

    [Delete("/api/v1/accounts/{accountId}")]
    Task<IApiResponse> UnlinkAccountAsync(int accountId);

    [Post("/api/v1/transactions/sync")]
    Task<IApiResponse> SyncTransactionsAsync();

    [Get("/api/v1/budgets")]
    Task<ApiResponse<List<BudgetResponse>>> GetBudgetsAsync();

    [Put("/api/v1/budgets/{category}")]
    Task<IApiResponse> SetBudgetAsync(string category, [Body] SetBudgetBody body);

    // Back to the suggested limit
    [Delete("/api/v1/budgets/{category}")]
    Task<IApiResponse> ClearBudgetAsync(string category);
}

public record LoginRequest(string Email, string Password, string? TwoFactorCode = null, string? TwoFactorRecoveryCode = null);
public record RegisterRequest(string Email, string Password);
public record RefreshTokenRequest(string RefreshToken);
public record ExchangeTokenRequest(string PublicToken);

// The app is a native client, so it never asks for the cookie: the refresh
// token comes in the body and is kept in SecureStorage (#115).
public record TokenResponse(string Token, string RefreshToken, int ExpiresIn = 0);
public record LinkTokenResponse(string LinkToken);
public record IdentityErrorDto(string Code, string Description);
