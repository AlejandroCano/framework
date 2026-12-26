using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using System.Threading.RateLimiting;
using Signum.API.Filters;
using Signum.Authorization.AuthToken;

namespace Signum.Authorization.ResetPassword;

[ResetPasswordLimit]
[ValidateModelFilter]
public class ResetPasswordController : ControllerBase
{
    [HttpPost("api/auth/forgotPasswordEmail"), SignumAllowAnonymous]
    public ForgotPasswordResponse ForgotPasswordEmail([Required, FromBody] ForgotPasswordRequest request)
    {
        try
        {
            if (string.IsNullOrEmpty(request.eMail))
                throw new ApplicationException(LoginAuthMessage.EnterYourUserEmail.NiceToString());

            ResetPasswordRequestLogic.SendResetPasswordRequestEmail(request.eMail);

            return new ForgotPasswordResponse()
            {
                success = true,
                title = LoginAuthMessage.RequestAccepted.NiceToString(),
                message = AuthServer.AvoidExplicitErrorMessages ? ResetPasswordMessage.IfEmailIsValidWeWillSendYouAnEmailToResetYourPassword.NiceToString()
                    : LoginAuthMessage.WeHaveSentYouAnEmailToResetYourPassword.NiceToString(),
            };
        }
        catch (Exception ex)
        {
            return new ForgotPasswordResponse()
            {
                success = false,
                message = ex.Message,
            };
        }
    }

    public class ForgotPasswordResponse
    { 
        public bool success { get; set; }
        public string message { get; set; }
        public string? title { get; set; }
    }

    [HttpPost("api/auth/resetPassword"), SignumAllowAnonymous]
    public ActionResult<LoginResponse> ResetPassword([Required, FromBody] ResetPasswordRequest request)
    {
        if (string.IsNullOrEmpty(request.newPassword))
            return ModelError("newPassword", LoginAuthMessage.PasswordMustHaveAValue.NiceToString());

        var rpr = ResetPasswordRequestLogic.ResetPasswordRequestExecute(request.code, request.newPassword, out var passwordError);

        if (rpr == null)
            return ModelError("newPassword", passwordError!);

        return new LoginResponse { userEntity = rpr.User, token = AuthTokenServer.CreateToken(rpr.User), authenticationType = "resetPassword" };
    }

    [HttpPost("api/auth/requestNewLink"), SignumAllowAnonymous]
    public void RequestNewLink([Required, FromBody] string code)
    {
        if (string.IsNullOrWhiteSpace(code))
            throw new ApplicationException(ResetPasswordMessage.TheCodeOfYourLinkIsIncorrect.NiceToString());

        ResetPasswordRequestLogic.RequestNewLink(code);
    }

    private BadRequestObjectResult ModelError(string field, string error)
    {
        ModelState.AddModelError(field, error);
        return new BadRequestObjectResult(ModelState);
    }
}

internal sealed class ResetPasswordLimitAttribute : ActionFilterAttribute
{
    private static readonly PartitionedRateLimiter<string> Limiter =
        PartitionedRateLimiter.Create<string, string>(ip => RateLimitPartition.GetFixedWindowLimiter(ip,
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        using var lease = Limiter.AttemptAcquire(context.HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
        if (!lease.IsAcquired)
            context.Result = new StatusCodeResult(429);
    }
}
