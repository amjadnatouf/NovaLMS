using Domain.Models.Entities;
using Microsoft.AspNetCore.Identity;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Mail;

namespace LMS.Blazor.Services;

public sealed class DevEmailPreviewStore
{
    private readonly ConcurrentDictionary<string, string> _latestLinks = new(StringComparer.OrdinalIgnoreCase);

    public const string Confirmation = "confirm";
    public const string PasswordReset = "reset";

    public void SetLink(string purpose, string email, string link) => _latestLinks[$"{purpose}:{email}"] = link;

    public string? GetLink(string purpose, string email) =>
        _latestLinks.TryGetValue($"{purpose}:{email}", out var link) ? link : null;
}

internal sealed class AppEmailSender : IEmailSender<ApplicationUser>
{
    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _env;
    private readonly ILogger<AppEmailSender> _logger;
    private readonly DevEmailPreviewStore _previewStore;

    public AppEmailSender(
        IConfiguration configuration,
        IWebHostEnvironment env,
        ILogger<AppEmailSender> logger,
        DevEmailPreviewStore previewStore)
    {
        _configuration = configuration;
        _env = env;
        _logger = logger;
        _previewStore = previewStore;
    }

    public bool IsSmtpConfigured => !string.IsNullOrWhiteSpace(_configuration["EmailSettings:Host"]);

    public Task SendConfirmationLinkAsync(ApplicationUser user, string email, string confirmationLink) =>
        SendOrPreviewAsync(
            email,
            "Confirm your Nova account",
            $"Please confirm your account by <a href='{confirmationLink}'>clicking here</a>.",
            confirmationLink,
            DevEmailPreviewStore.Confirmation);

    public Task SendPasswordResetLinkAsync(ApplicationUser user, string email, string resetLink) =>
        SendOrPreviewAsync(
            email,
            "Reset your Nova password",
            $"Please reset your password by <a href='{resetLink}'>clicking here</a>.",
            resetLink,
            DevEmailPreviewStore.PasswordReset);

    public Task SendPasswordResetCodeAsync(ApplicationUser user, string email, string resetCode) =>
        SendOrPreviewAsync(
            email,
            "Your Nova password reset code",
            $"Please reset your password using the following code: <strong>{resetCode}</strong>",
            null,
            DevEmailPreviewStore.PasswordReset);

    private async Task SendOrPreviewAsync(string email, string subject, string htmlMessage, string? rawLink, string purpose)
    {
        var decodedLink = rawLink is null ? null : WebUtility.HtmlDecode(rawLink);

        if (_env.IsDevelopment() && decodedLink is not null)
        {
            _previewStore.SetLink(purpose, email, decodedLink);
        }

        var host = _configuration["EmailSettings:Host"];
        if (string.IsNullOrWhiteSpace(host))
        {
            _logger.LogInformation("Email not sent (SMTP not configured). To: {Email}, Subject: {Subject}, Link: {Link}",
                email, subject, decodedLink ?? "(code)");
            return;
        }

        var port = int.TryParse(_configuration["EmailSettings:Port"], out var p) ? p : 587;
        var enableSsl = !bool.TryParse(_configuration["EmailSettings:EnableSsl"], out var ssl) || ssl;
        var username = _configuration["EmailSettings:Username"];
        var password = _configuration["EmailSettings:Password"];
        var fromEmail = _configuration["EmailSettings:FromEmail"] ?? "noreply@lexicon-lms.local";

        using var client = new SmtpClient(host, port)
        {
            EnableSsl = enableSsl
        };

        if (!string.IsNullOrWhiteSpace(username) && !string.IsNullOrWhiteSpace(password))
        {
            client.Credentials = new NetworkCredential(username, password);
        }

        using var message = new MailMessage(fromEmail, email, subject, htmlMessage)
        {
            IsBodyHtml = true
        };

        try
        {
            await client.SendMailAsync(message);
        }
        catch (SmtpException ex)
        {
            // Don't break the account flow (and don't reveal account existence) on mail failures.
            _logger.LogError(ex, "Failed to send email '{Subject}' to {Email}.", subject, email);
        }
    }
}
