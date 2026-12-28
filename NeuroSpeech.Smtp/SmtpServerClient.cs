using Microsoft.Extensions.Caching.Memory;
using MimeKit;
using NeuroSpeech.Acme;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace NeuroSpeech.Smtp;

public class SmtpServerClient : IDisposable
{

    public SmtpServerClient(
        JsonLogger logger,
        CertificateStore certificateStore,
        SpfVerificationService spfVerificationService,
        IMemoryCache cache,
        ISmtpReceiver smtpReceiver)
    {
        this.logger = logger;
        this.certificateStore = certificateStore;
        this.spfVerificationService = spfVerificationService;
        this.cache = cache;
        this.smtpReceiver = smtpReceiver;
        this.host = System.Environment.GetEnvironmentVariable("SMTP_HOST");
    }

    public string RemoteIPAddress { get; private set; } = "";
    public string ReverseDnsName { get; private set; } = "";
    private TcpClient? client;
    private Stream? stream;
    private LineFeedReader reader;
    private readonly JsonLogger logger;
    private readonly CertificateStore certificateStore;
    private readonly SpfVerificationService spfVerificationService;
    private readonly IMemoryCache cache;
    private readonly ISmtpReceiver smtpReceiver;
    private readonly string? host;
    private bool secure;
    private bool shouldContinue;

    public MailboxAddress? From { get; private set; }
    private List<MailboxAddress>? to;
    public string HeloHostName { get; private set; }
    private object maxMessageSize;
    internal bool DisableSpfCheck;

    private List<string> logs = new List<string>();

    public void Dispose()
    {
        try
        {
            reader?.Dispose();
            reader = null!;
        } catch { 
        }
        try
        {
            client?.Dispose();
            client = null;
        } catch { }
    }

    internal async Task RunAsync(TcpClient client)
    {
        // get remote address...

        await ResolveRemoteIP(client);

        await WriteLineAsync($"220 SocialMail ESMTP 1.0 Ready");
        if(!this.secure)
        {
            await ProcessPlainTextCommands();
            if (this.client == null)
            {
                return;
            }
        }

        this.shouldContinue = true;
        var logOnConsole = false;
        try
        {
            while (this.shouldContinue)
            {
                try
                {
                    var line = await reader.ReadLineAsync();
                    logs.Add(">> " + line);

                    if (line == null)
                    {
                        return;
                    }

                    string arg = "";

                    if (line.IfStartsWith("RCPT TO:", out arg))
                    {
                        await this.CommandRCPT(arg);
                        continue;
                    }

                    if (line.IfStartsWith("MAIL FROM:", out arg))
                    {
                        await this.CommandMailFrom(arg);
                        continue;
                    }

                    if (line.IfStartsWith("RSET", out arg))
                    {
                        await this.CommandRSET();
                        continue;
                    }

                    if (line.IfStartsWith("HELO", out arg))
                    {
                        await CommandHELO(arg);
                        continue;
                    }

                    if (line.IfStartsWith("EHLO", out arg))
                    {
                        await CommandEHLO(arg);
                        continue;
                    }

                    if (line.IfStartsWith("DATA", out arg))
                    {
                        await CommandData(arg);
                        continue;
                    }

                    if (line.IfStartsWith("QUIT", out arg))
                    {
                        this.shouldContinue = false;
                        break;
                    }

                    await WriteLineAsync("440 Unknown Command");
                } catch (SmtpException ex)
                {
                    logOnConsole = true;
                    var line = ex.ExtendedStatus != null
                        ? $"{ex.Status} {ex.ExtendedStatus} {ex.Message}"
                        : $"{ex.Status} {ex.Message}";
                    await WriteLineAsync(line);
                }

            }

            if(logOnConsole)
            {
                logger.Log(new
                {
                    smtp = "has-error",
                    logs
                });
            }
            await this.Destroy();
        }
        catch( SocketClosedException)
        {
            // do nothing...
            await this.Destroy();
        }
        catch (Exception ex)
        {
            logger.Log(new { 
                error = ex.Message,
                details = ex.ToString(),
                logs
            });
            await this.Destroy();
        }

    }

    private async Task CommandData(string arg)
    {

        await this.WriteLineAsync("354 Ready");

        var file = Path.GetTempFileName();
        for(; ;)
        {
            var line = await reader.ReadLineAsync();
            if(line.StartsWith('.')) 
            {
                if(line.Length == 1)
                {
                    break;
                }
                await System.IO.File.AppendAllTextAsync(file, $"{line.Substring(1)}\r\n");
                continue;
            }
            await System.IO.File.AppendAllTextAsync(file, line + "\r\n");
        }

        await smtpReceiver.DataAsync(this, this.From, this.to, file);

        await this.WriteLineAsync("250 2.0.0 OK");

        this.From = null;
        this.to = null;

    }

    private async Task CommandEHLO(string arg)
    {
        this.HeloHostName = arg;
        var features = new string[] {
                            "250-OK",
                            $"250-SIZE { this.maxMessageSize}",
                            // "250-8BITMIME", // will support 8BITMIME in future...
                            "250-SMTPUTF8",
                            "250-ENHANCEDSTATUSCODES",
                            "250 OK"
                        };
        await this.WriteLineAsync(string.Join("\r\n", features));
    }

    private async Task CommandHELO(string arg)
    {
        this.HeloHostName = arg;
        await this.WriteLineAsync("250 OK");
    }

    private async Task CommandRSET()
    {
        this.From = null;
        this.to = null;
        await this.WriteLineAsync("250 2.1.5 OK");
    }

    private async Task CommandMailFrom(string arg)
    {
        if(this.From != null)
        {
            await this.WriteLineAsync(SmtpStatus.BadSequenceOfCommand);
            return;
        }
        var a = SmtpParser.ParseAddress(arg);
        this.From = a.address;
        if(this.From == null)
        {
            await this.WriteLineAsync(SmtpStatus.FailedParsingMailFrom);
            return;
        }

        if (!this.DisableSpfCheck)
        {

            // verify SPF first...
            var error = await spfVerificationService.VerifyAsync(
                this.From,
                this.RemoteIPAddress,
                this.HeloHostName,
                this.ReverseDnsName);

            if (error != null)
            {
                await this.WriteLineAsync(error);
                logger.Log(new
                {
                    smtp = "has-error",
                    logs,
                    this.RemoteIPAddress,
                    error = error.ToString(),
                });
                return;
            }
        }

        var status = await smtpReceiver.MailFromAsync(this, this.From);
        // await this.WriteLineAsync("250 2.1.5 OK");
        await this.WriteLineAsync(status);
    }

    private async Task CommandRCPT(string arg)
    {
        if(this.From == null)
        {
            await this.WriteLineAsync(SmtpStatus.BadSequenceOfCommand);
            return;
        }
        var parsed = SmtpParser.ParseAddress(arg);
        if(parsed.address == null)
        {
            await this.WriteLineAsync(SmtpStatus.FailedParsingRcpt);
            return;
        }
        (this.to ??= new ()).Add(parsed.address);
        await smtpReceiver.RcptToAsync(this, parsed.address);
        await this.WriteLineAsync("250 2.1.5 OK");
    }

    private async Task ProcessPlainTextCommands()
    {
        for(; ;)
        {
            var line = await reader.ReadLineAsync();
            logs.Add(">> " + line);
            if (string.IsNullOrEmpty(line))
            {
                this.shouldContinue = false;
                await this.Destroy();
                return;
            }
            var tokens = line.Split(' ');
            switch(tokens[0].ToUpper().Trim())
            {
                case "HELO":
                    await this.SendResponse(250, $"Hello { (tokens.Length > 1 ? tokens[1] : "localhost")}");
                    break;
                case "EHLO":
                    await this.WriteLineAsync("250-OK\r\n250-REQUIRETLS\r\n250-STARTTLS\r\n250 OK");
                    break;
                case "QUIT":
                    await this.Destroy();
                    return;
                case "STARTTLS":
                    await this.UpgradeAsServerTLS();
                    return;
                default:
                    await WriteLineAsync("501 Please use STARTTLS before any command");
                    break;
            }
        }
    }

    private Task SendResponse(int code, string text)
    {
        return WriteLineAsync($"{code} {text}");
    }

    async Task Destroy()
    {
        try
        {
            await this.WriteLineAsync("250 Closing Channel");
            this.client?.Dispose();
            this.client = null;
        } catch
        {
            // do not log..
        }
    }

    private async Task UpgradeAsServerTLS()
    {
        var cert = this.host != null
            ? await certificateStore.GetAsync(this.host)
            : await certificateStore.Create24HourCertificate("smtp-server");

        var key = $"ssl-context-{cert.Thumbprint}";

        var secureContext = cache.GetOrCreate(key, (ci) => new SslServerAuthenticationOptions {
            ServerCertificateContext = SslStreamCertificateContext.Create(cert, null),
            AllowRenegotiation = true,
        });

        await this.WriteLineAsync("220 Ready for TLS");

        var s = new SslStream(this.stream!);
        await s.AuthenticateAsServerAsync(secureContext!);

        this.stream = s;
        // dispose previous...
        this.reader.Dispose();
        this.reader = new LineFeedReader(s);
    }

    private async Task WriteLineAsync(string v)
    {
        logs.Add("<< " + v);
        var buf = System.Text.Encoding.ASCII.GetBytes(v + "\r\n");
        await this.stream!.WriteAsync(buf);
        await this.stream.FlushAsync();
    }

    private async Task ResolveRemoteIP(TcpClient client)
    {
        this.client = client;
        this.stream = client.GetStream();
        this.reader = new LineFeedReader(this.stream);
        if (client.Client.RemoteEndPoint is IPEndPoint ipEP)
        {
            var ip = ipEP.Address;
            if(ip.IsIPv4MappedToIPv6)
            {
                ip = ip.MapToIPv4();
            }
            this.RemoteIPAddress = ip.ToString();
            try
            {
                var r = await Dns.GetHostEntryAsync(ip);
                if (!string.IsNullOrEmpty(r?.HostName))
                {
                    this.ReverseDnsName = r.HostName;
                }
            }
            catch (Exception ex)
            {
                this.ReverseDnsName = this.RemoteIPAddress;
                logger.LogError(new {
                    error = ex.Message,
                    ip = this.RemoteIPAddress
                });
            }
        }
    }
}
