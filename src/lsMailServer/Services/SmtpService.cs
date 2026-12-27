using lsMailServer.Configuration;
using lsMailServer.RestApi;
using LumiSoft.Net;
using LumiSoft.Net.AUTH;
using LumiSoft.Net.Log;
using LumiSoft.Net.Mail;
using LumiSoft.Net.SMTP;
using LumiSoft.Net.SMTP.Client;
using LumiSoft.Net.SMTP.Server;
using LumiSoft.Net.TCP;
using System.Net;
using System.Text.Json;
using System.Net.Sockets;

namespace lsMailServer.Services
{
    /// <summary>
    /// Hosted background service that manages the inbound SMTP server lifecycle,
    /// listener endpoints, TLS certificates, authentication, and message storage/relay routing.
    /// </summary>
    public class SmtpService : IHostedService, IDisposable
    {
        private readonly ILogger<SmtpService> _logger;
        private readonly IConfiguration _configuration;
        private readonly FailedAuthLimiterService _failedAuthLimiterService;
        private readonly IDatabaseService _dbService;
        private readonly MailStoreService _mailStoreService;
        private readonly SMTP_Server _smtpServer;
        private readonly SmtpRelayService _relayServer;

        private bool _validateSender;
        private bool _validateDkimSignature;
        private ServerMode _serverMode = ServerMode.FullServer;

        /// <summary>
        /// Initializes a new instance of the <see cref="SmtpService"/> class.
        /// </summary>
        /// <param name="logger">The logger used to record SMTP server and session diagnostics.</param>
        /// <param name="configuration">The application configuration containing the <c>SmtpServer</c> section.</param>
        /// <param name="failedAuthLimiterService">The rate limiter service used to track and block repeated failed authentication attempts.</param>
        /// <param name="dbService">The database service used to validate domains, email addresses, users, and quotas.</param>
        /// <param name="mailStoreService">The mail store service used to create temporary message streams and deliver local messages.</param>
        /// <param name="relayService">The outbound SMTP relay service used to queue messages addressed to external recipients.</param>
        public SmtpService(
            ILogger<SmtpService> logger,
            IConfiguration configuration,
            FailedAuthLimiterService failedAuthLimiterService,
            IDatabaseService dbService,
            MailStoreService mailStoreService,
            SmtpRelayService relayService)
        {
            _logger = logger;
            _configuration = configuration;
            _failedAuthLimiterService = failedAuthLimiterService;
            _dbService = dbService;
            _mailStoreService = mailStoreService;
            _relayServer = relayService;

            _smtpServer = new SMTP_Server();
            _smtpServer.Error += (s, e) => {
                _logger.LogError(e.Exception, "Error in SMTP server.");
            };
            _smtpServer.SessionCreatedAsync += SessionCreated;            
            _smtpServer.Logger = new Logger();
            _smtpServer.Logger.WriteLog += SessionLog;
        }

        #region method Dispose

        /// <summary>
        /// Releases all resources used by the underlying <see cref="SMTP_Server"/> instance.
        /// </summary>
        public void Dispose()
        {
            _smtpServer.Dispose();
        }

        #endregion


        #region Event handlers

        #region method SessionCreated

        /// <summary>
        /// Raised when a new client TCP session is accepted by the SMTP server.
        /// Configures session-level error logging, SASL authentication mechanisms, and SMTP command handlers.
        /// </summary>
        /// <param name="e">The event arguments containing the newly created <see cref="SMTP_Session"/>.</param>
        private Task SessionCreated(TCP_Server_e_SessionCreated<SMTP_Session> e)
        {
            // Raised when error occurs in session.
            e.Session.ErrorAsync += (eArgs) => {
                _logger.LogError(eArgs.Exception, "SMTP session error from {RemoteIp} (Session: {SessionId}).", e.Session.RemoteEndPoint?.Address, e.Session.ID);
                return Task.CompletedTask;
            };

            // Add SASL plain authentication.
            var sasPlain = new AUTH_SASL_Server_Plain(true);
            sasPlain.AuthenticateAsync += (eArgs) => { 
                return AuthPlainAsync(eArgs, e.Session);
            };
            e.Session.Authentications.Add(sasPlain.Name,sasPlain);

            e.Session.MailFromAsync += MailFromAsync;
            e.Session.RcptToAsync += RcptToAsync;
            e.Session.MessageStoringBeginAsync += MessageStoringBeginAsync;
            e.Session.MessageStoringCancelAsync += MessageStoringCancelAsync;
            e.Session.MessageStoringCompleteAsync += MessageStoringCompleteAsync;

            return Task.CompletedTask;
        }

        #endregion

        #region method SessionLog

        /// <summary>
        /// Raised when the underlying protocol logger writes a session log entry,
        /// forwarding protocol wire traffic, diagnostic events, and exceptions to <see cref="_logger"/>.
        /// </summary>
        /// <param name="sender">The source of the log event.</param>
        /// <param name="eArgs">The event arguments containing the <see cref="LogEntry"/> to record.</param>
        private void SessionLog(object? sender, WriteLogEventArgs eArgs)
        {
            var entry = eArgs.LogEntry;
            string remoteEp = "unknown";

            if (entry.RemoteEndPoint != null) {
                var address = entry.RemoteEndPoint.Address.IsIPv4MappedToIPv6
                    ? entry.RemoteEndPoint.Address.MapToIPv4()
                    : entry.RemoteEndPoint.Address;

                remoteEp = address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
                    ? $"[{address}]:{entry.RemoteEndPoint.Port}"
                    : $"{address}:{entry.RemoteEndPoint.Port}";
            }

            if (entry.EntryType == LogEntryType.Exception) {
                if (_logger.IsEnabled(LogLevel.Debug)) {
                    _logger.LogDebug(
                        entry.Exception,
                        "SMTP protocol error (Session: {SessionId}, Remote: {RemoteEp}, User: {User}): {Text}",
                        entry.ID,
                        remoteEp,
                        entry.UserIdentity?.Name ?? "-",
                        entry.Text);
                }
                return;
            }

            LogLevel targetLevel = entry.EntryType == LogEntryType.Text
                ? LogLevel.Debug
                : LogLevel.Trace;

            if (!_logger.IsEnabled(targetLevel)) {
                return; // Zero allocation when Trace/Debug is disabled
            }

            _logger.Log(
                targetLevel,
                "[{EntryType}] (Session: {SessionId}, Remote: {RemoteEp}, User: {User}, Size: {Size}) {Text}",
                entry.EntryType,
                entry.ID,
                remoteEp,
                entry.UserIdentity?.Name ?? "-",
                entry.Size,
                entry.Text);
        }

        #endregion

        #region method AuthPlainAsync

        /// <summary>
        /// Raised when an <c>AUTH PLAIN</c> command is received from a client session.
        /// Validates user credentials against the database while enforcing failed-attempt rate limiting.
        /// </summary>
        /// <param name="eArgs">The SASL authentication event arguments containing credentials and authentication state.</param>
        /// <param name="session">The active <see cref="SMTP_Session"/> requesting authentication.</param>
        private async Task AuthPlainAsync(AUTH_e_Authenticate eArgs, SMTP_Session session)
        {
            try {
                if(_failedAuthLimiterService.IsBlocked(session.RemoteEndPoint.Address, eArgs.UserName, out _)) {
                    eArgs.IsAuthenticated = false;
                }
                else if (await _dbService.AuthenticateUserAsync(eArgs.UserName, eArgs.Password) != null) {
                    eArgs.IsAuthenticated = true;

                    _logger.LogInformation(
                        "User '{UserName}' authenticated successfully from {RemoteIp} (Session: {SessionId})",
                        eArgs.UserName,
                        session.RemoteEndPoint.Address,
                        session.ID);
                }
                else if(await _dbService.GetUserAsync(eArgs.UserName) != null) {
                    _failedAuthLimiterService.RecordFailure(session.RemoteEndPoint.Address, eArgs.UserName);
                }
            }
            catch (Exception ex) {
                _logger.LogError(
                    ex,
                    "Error during SMTP authentication for user '{UserName}' from {RemoteIp} (Session: {SessionId}).",
                    eArgs.UserName,
                    session.RemoteEndPoint?.Address,
                    session.ID);
            }
        }

        #endregion

        #region method MailFromAsync

        /// <summary>
        /// Raised when a <c>MAIL FROM</c> command is received.
        /// Validates local sender existence, authenticated user send-as permissions and daily quotas,
        /// and anti-spam sender checks (PTR, SPF, MX) for unauthenticated external clients.
        /// </summary>
        /// <param name="eArgs">The <c>MAIL FROM</c> event arguments containing the sender address and SMTP response.</param>
        private async Task MailFromAsync(SMTP_e_MailFrom eArgs)
        {
            string fromAddress = eArgs.MailFrom.Address?.ToString() ?? "";

            try{
                IPAddress remoteIP = eArgs.Session.RemoteEndPoint.Address;                

                if (_serverMode == ServerMode.AuthenticatedRelayOnly && !eArgs.Session.IsAuthenticated) {
                    eArgs.Response = new(530, new(5, 7, 0), "Authentication required.");
                    return;
                }

                if (_serverMode == ServerMode.FullServer || _serverMode == ServerMode.LocalOnly) {                
                    // Local domain, check if aaddress exists.
                    if (eArgs.MailFrom.Address != null && await _dbService.DomainExistsAsync(eArgs.MailFrom.Address.Domain)) {
                        if(!await _dbService.EmailAddressExistsAsync(fromAddress)) {
                            eArgs.Response = new (550, new (5, 1, 1), $"Sender address '{fromAddress}' does not exist.");

                            return;
                        }
                    }
                
                    if (eArgs.Session.AuthenticatedUserIdentity != null) {
                        var user = await _dbService.GetUserAsync(eArgs.Session.AuthenticatedUserIdentity.Name);
                        if (user != null) {
                            // Check if the authenticated user is allowed to send as the envelope MAIL FROM address.
                            var result = SendAsPolicy.Evaluate(fromAddress, user.Value.EmailAddresses, user.Value.AllowedSendAs, null);
                            if (!result.IsAllowed) {
                                eArgs.Response = result.DenialResponse!;

                                return;
                            }

                            // Check user daily send qouta limit.
                            if (user.Value.QuotaSentCountToday >= user.Value.QuotaMaxDailySends) {
                                eArgs.Response = new (552,new SMTP_t_EnhancedStatusCode(5,5,2),"Daily sending quota exceeded. Please try again tomorrow.");
                            
                                return;
                            }
                        }
                    }
                }
                
                // Check non-authetnticated users for SPF -> MX -> domain.
                if(_validateSender && !eArgs.Session.IsAuthenticated && !IsLanOrLocalIp(remoteIP)){
                    var result = await SMTP_SenderValidator.ValidateAsync(remoteIP,eArgs.Session.EhloHost!,fromAddress);
                    eArgs.Response = result.Response;
                }
            }
            catch (Exception ex) {
                _logger.LogError(
                    ex,
                    "Error during SMTP MAIL FROM validation for '{MailFrom}' from {RemoteIp} (Session: {SessionId}).",
                    fromAddress,
                    eArgs.Session.RemoteEndPoint?.Address,
                    eArgs.Session.ID);
            }
        }

        #endregion

        #region method RcptToAsync

        /// <summary>
        /// Raised when a <c>RCPT TO</c> command is received.
        /// Validates local recipient existence and mailbox storage quotas, or checks relay authorization for external recipients.
        /// </summary>
        /// <param name="eArgs">The <c>RCPT TO</c> event arguments containing the recipient address and SMTP response.</param>
        private async Task RcptToAsync(SMTP_e_RcptTo eArgs)
        {
            string toAddress = eArgs.RcptTo.Address.ToString();

            try {
                if (_serverMode == ServerMode.AuthenticatedRelayOnly) {
                    eArgs.Response = new SMTP_ServerResponse(250, new SMTP_t_EnhancedStatusCode(2,1,5), "Recipient ok.");

                    return;
                }

                if (_serverMode == ServerMode.Gateway) {
                    var relaySettings = _configuration.GetSection("SmtpRelay").Get<SmtpRelaySettings>() ?? new SmtpRelaySettings();
                    eArgs.Response = await VerifyRecipientWithSmartHostAsync(eArgs.Session.From!, eArgs.RcptTo, relaySettings, CancellationToken.None);

                    return;
                }

                // Check if the email exists and is domain and user is enabled
                if (await _dbService.EmailAddressExistsAsync(toAddress)) {
                    var user = await _dbService.ResolveUserAsync(toAddress);
                    if (user == null) {
                        _logger.LogError("Error during RCPT TO validation.");
                        eArgs.Response = new SMTP_ServerResponse(451, null, "Temporary error during recipient validation.");

                        return;
                    }
                    // Check storage quota.
                    if (user.Value.QuotaCurrentUsageBytes > user.Value.QuotaMailboxSize) {
                        eArgs.Response = new SMTP_ServerResponse(550, new SMTP_t_EnhancedStatusCode(5,2,2), "Mailbox storage quota exceeded.");

                        return;
                    }

                    eArgs.Response = new SMTP_ServerResponse(250, new SMTP_t_EnhancedStatusCode(2,1,5), "Recipient ok.");
                }
                else{
                    if (_serverMode == ServerMode.LocalOnly) {
                        eArgs.Response = new SMTP_ServerResponse(550, new SMTP_t_EnhancedStatusCode(5, 7, 1), "Relay access denied.");
                        return;
                    }

                    // Check if the domain exists and is enabled
                    if (await _dbService.DomainExistsAsync(eArgs.RcptTo.Address.Domain)) {
                        eArgs.Response = new SMTP_ServerResponse(550, new SMTP_t_EnhancedStatusCode(5,1,1), "User unknown.");
                    }
                    else if (eArgs.Session.IsAuthenticated) {
                        eArgs.Response = new SMTP_ServerResponse(250, new SMTP_t_EnhancedStatusCode(2,1,5), "Recipient ok.");
                    }
                    else {
                        eArgs.Response = new SMTP_ServerResponse(550,new SMTP_t_EnhancedStatusCode(5,7,1), "Relay access denied.");
                    }
                }
            }
            catch (Exception ex) {
                _logger.LogError(
                    ex,
                    "Error during SMTP RCPT TO validation for '{RcptTo}' from {RemoteIp} (Session: {SessionId}).",
                    toAddress,
                    eArgs.Session.RemoteEndPoint?.Address,
                    eArgs.Session.ID);
                eArgs.Response = new SMTP_ServerResponse(451, null, "Temporary error during recipient validation.");
            }
        }

        #endregion

        #region method MessageStoringBeginAsync

        /// <summary>
        /// Raised when a <c>DATA</c> or <c>BDAT</c> command requires a stream to buffer the incoming message.
        /// </summary>
        /// <param name="eArgs">The event arguments used to assign the destination temporary message stream.</param>
        private Task MessageStoringBeginAsync(SMTP_e_MessageStoringBegin eArgs)
        {
            try {
                // Create a temporary file stream in the server-wide temporary directory
                eArgs.StoreStream = _mailStoreService.CreateTempMessageStream();
            }
            catch (Exception ex) {
                _logger.LogError(
                    ex,
                    "Error creating temporary message stream from {RemoteIp} (Session: {SessionId}).",
                    eArgs.Session.RemoteEndPoint?.Address,
                    eArgs.Session.ID);
            }

            return Task.CompletedTask;
        }

        #endregion

        #region method MessageStoringCancelAsync

        /// <summary>
        /// Raised when message transfer is aborted due to client disconnect, read error, or session inactivity timeout.
        /// </summary>
        /// <param name="eArgs">The event arguments containing the temporary message stream to dispose.</param>
        private async Task MessageStoringCancelAsync(SMTP_e_MessageStoringCancel eArgs)
        {
            try{
                // Release stream.
                await eArgs.Stream.DisposeAsync();
            }
            catch (Exception ex) {
                _logger.LogError(
                    ex,
                    "Error disposing temporary message stream from {RemoteIp} (Session: {SessionId}).",
                    eArgs.Session.RemoteEndPoint?.Address,
                    eArgs.Session.ID);
            }
        }

        #endregion

        #region method MessageStoringCompleteAsync

        /// <summary>
        /// Raised when an incoming message has been completely received by the server.
        /// Parses required RFC 5322 headers, verifies optional DKIM signatures, and delivers the message to local mailboxes or the outbound relay queue.
        /// </summary>
        /// <param name="eArgs">The event arguments containing the stored message stream, session state, and SMTP response.</param>
        private async Task MessageStoringCompleteAsync(SMTP_e_MessageStoringComplete eArgs)
        {
            Mail_Message message;            

            try {
                var from = eArgs.Session.From!;
                
                try {
                    eArgs.Stream.Position = 0;
                    message = Mail_Message.ParseFromStream(eArgs.Stream,true,false);
                    eArgs.Stream.Position = 0;

                    // Per RFC 5322 §3.6 (Internet Message Format), only From and Date fields are strictly required
                    if(message.From == null) {                    
                        eArgs.Response = new (550, new (5, 6, 0), "Message rejected: missing required 'From' header.");

                        _logger.LogWarning(
                            "SMTP message rejected: Missing From header. RemoteIp: {RemoteIp}, Session: {SessionId}.",
                            eArgs.Session.RemoteEndPoint?.Address,
                            eArgs.Session.ID);

                        return;
                    }
                    if(message.Date == null) {
                        eArgs.Response = new (550, new (5, 6, 0), "Message rejected: missing required 'Date' header.");

                        _logger.LogWarning(
                            "Message rejected: missing required 'Date' header. RemoteIp: {RemoteIp}, Session: {SessionId}.",
                            eArgs.Session.RemoteEndPoint?.Address,
                            eArgs.Session.ID);

                        return;
                    }
                }
                catch {
                    eArgs.Response = new (550, new (5, 6, 0), "Malformed message format or invalid headers.");

                    _logger.LogWarning(
                            "Malformed message format or invalid headers. RemoteIp: {RemoteIp}, Session: {SessionId}.",
                            eArgs.Session.RemoteEndPoint?.Address,
                            eArgs.Session.ID);

                    return;
                }

                if (message.Received?.Length > 20) {
                    eArgs.Response = new(550, new(5, 4, 6), "Routing loop detected.");

                    _logger.LogWarning(
                            "Routing loop detected. RemoteIp: {RemoteIp}, Session: {SessionId}.",
                            eArgs.Session.RemoteEndPoint?.Address,
                            eArgs.Session.ID);

                    return;
                }

                if(_validateDkimSignature && message.Header.Contains("DKIM-Signature")) {
                    var result = await DkimService.VerifySignatureAsync(eArgs.Stream);
                    if(!result.IsValid) {
                        eArgs.Response = new (550, new (5, 7, 20), "Message rejected: Invalid DKIM signature.");

                        _logger.LogWarning(
                            "Message rejected: Invalid DKIM signature. RemoteIp: {RemoteIp}, Session: {SessionId}.",
                            eArgs.Session.RemoteEndPoint?.Address,
                            eArgs.Session.ID);

                        return;
                    }
                }

                _logger.LogInformation(
                    "SMTP message received. From: {From}, To: {To}, MessageId: {MessageId}, RemoteIp: {RemoteIp}, Session: {SessionId}.",
                    from.Address?.ToString() ?? "",
                    string.Join(", ", eArgs.Session.To.Select(x => x.Address.ToString())),
                    message.MessageID,
                    eArgs.Session.RemoteEndPoint?.Address,
                    eArgs.Session.ID);

                foreach(var recipient in eArgs.Session.To) {
                    string toAddress = recipient.Address.ToString();

                    if (_serverMode == ServerMode.FullServer || _serverMode == ServerMode.LocalOnly) {
                        UserInfo? user = await _dbService.ResolveUserAsync(toAddress);
                        // Local user
                        if (user != null) {
                            bool keepLocalCopy = true;
                            // Handle email forwarding if enabled for the user.
                            if (user.Value.ForwardEnabled && !string.IsNullOrEmpty(user.Value.ForwardAddresses)) {
                                if (from.Address != null && !message.Header.Contains("X-lsMailServer-Forwarded")) {
                                    keepLocalCopy = user.Value.ForwardKeepLocalCopy;
                                    var forwardAddresses = user.Value.ForwardAddresses.Split([',',';'], StringSplitOptions.RemoveEmptyEntries);
                                    foreach (var forwardAddress in forwardAddresses) {
                                        string forwardAddressDomain = "";
                                        if(forwardAddress.IndexOf('@') > -1) {
                                            forwardAddressDomain = forwardAddress.Split('@')[1];
                                        }

                                        UserInfo? forwardUser = await _dbService.ResolveUserAsync(forwardAddress);
                                        // Local user, store in user mailbox.
                                        if (forwardUser != null) {
                                            await _mailStoreService.StoreMessageAsync(
                                                forwardUser.Value.UserName,
                                                "Inbox",
                                                eArgs.Stream,
                                                [],
                                                DateTime.Now,
                                                message);
                                        }
                                        // Nonexistent local user, just skip it.
                                        else if (await _dbService.DomainExistsAsync(forwardAddressDomain)) {
                                        }
                                        // External recipient, relay it.
                                        else {
                                            // Add a custom header for loop detection forwarded messages and prevent infinite loops.
                                            using var tempStream =  _mailStoreService.CreateTempMessageStream();
                                            await tempStream.WriteAsync(System.Text.Encoding.UTF8.GetBytes($"X-lsMailServer-Forwarded: {forwardAddress}\r\n"));
                                            eArgs.Stream.Position = 0;
                                            await eArgs.Stream.CopyToAsync(tempStream);
                                            tempStream.Position = 0;

                                            await _relayServer.StoreMessageAsync(
                                                toAddress,
                                                forwardAddress.Trim(),
                                                from.SmtpUtf8,
                                                tempStream,
                                                null,
                                                null,
                                                SMTP_t_DSN_Ret.FullMessage,
                                                recipient.Notify
                                            );
                                        }
                                    }
                                }                                
                            }

                            if (keepLocalCopy) {
                                await _mailStoreService.StoreMessageAsync(
                                    user.Value.UserName, 
                                    "Inbox", 
                                    eArgs.Stream, 
                                    [], 
                                    DateTime.Now,
                                    message);
                            }

                            continue;
                        }
                    }

                    if (_serverMode == ServerMode.LocalOnly) {
                        _logger.LogWarning(
                            "Unexpected external recipient '{Recipient}' in LocalOnly mode. RemoteIp: {RemoteIp}, Session: {SessionId}.",
                            toAddress,
                            eArgs.Session.RemoteEndPoint?.Address,
                            eArgs.Session.ID);
                    }
                    // External recipient (relay)
                    else {
                        await _relayServer.StoreMessageAsync(
                            from.Address?.ToString() ?? string.Empty,
                            toAddress,
                            from.SmtpUtf8,
                            eArgs.Stream,
                            from.ENVID,
                            recipient.ORCPT,
                            from.RET,
                            recipient.Notify
                        );
                    }
                }

                if (eArgs.Session.AuthenticatedUserIdentity != null) {
                    await _dbService.IncrementDailySendCountAsync(eArgs.Session.AuthenticatedUserIdentity.Name);
                }
            }
            catch (Exception ex) {
                _logger.LogError(
                    ex,
                    "Error processing stored message from {RemoteIp} (Session: {SessionId}).",
                    eArgs.Session.RemoteEndPoint?.Address,
                    eArgs.Session.ID);
                eArgs.Response = new (554, new (5,7,1), "Temporary local processing error.");
            }
            finally{
                await eArgs.Stream.DisposeAsync();
            }
        }

        #endregion

        #endregion


        #region method StartAsync

        /// <summary>
        /// Applies current <c>SmtpServer</c> configuration settings, initializes TLS listen endpoints, and starts the SMTP server.
        /// </summary>
        /// <param name="cancellationToken">A token that signals when the start operation should be canceled.</param>
        /// <returns>A completed <see cref="Task"/> once the SMTP server has been configured and started.</returns>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (_smtpServer.IsRunning) {
                _smtpServer.Stop();
            }

            var generalSettings = _configuration.GetSection("General").Get<GeneralSettings>() ?? new();
            var settings = _configuration.GetSection("SmtpServer").Get<SmtpServerSettings>() ?? new();

            if (!settings.Enabled) {
                _logger.LogInformation("SMTP server is disabled in configuration.");
                return Task.CompletedTask;
            }

            _validateSender = settings.EnableSenderValidation;
            _validateDkimSignature = settings.EnableDkimValidation;
            _serverMode = generalSettings.ServerMode;
           
            var smtpEndpoints = new List<TCP_ServerEndpoint>();
            foreach(var listenEp in settings.ListenEndpoints) {
                try {
                    var hostName = listenEp.HostName;
                    var tlsMode = TCP_ServerTlsMode.None;
                    if(string.Equals(listenEp.TlsMode, "Implicit", StringComparison.OrdinalIgnoreCase)) {
                        tlsMode = TCP_ServerTlsMode.Implicit;
                    }
                    else if (string.Equals(listenEp.TlsMode, "Explicit", StringComparison.OrdinalIgnoreCase)) {
                        tlsMode = TCP_ServerTlsMode.Explicit;
                    }
                    var certFileName = !string.IsNullOrEmpty(listenEp.CertFileName) ? listenEp.CertFileName : "default.pfx";
                    var certPassword = listenEp.CertPassword ?? "";
                    var cert = tlsMode != TCP_ServerTlsMode.None || !string.IsNullOrEmpty(listenEp.CertFileName)
                        ? Program.LoadOrCreateCert(certFileName, certPassword, hostName, _logger)
                        : null;
                    
                    smtpEndpoints.Add(new TCP_ServerEndpoint(
                        hostName,
                        listenEp.IP,
                        listenEp.Port,
                        tlsMode,
                        cert
                    ));

                    _logger.LogInformation(
                        "Configured SMTP endpoint {HostName} on {IP}:{Port} (TLS: {TlsMode})",
                        listenEp.HostName,
                        listenEp.IP.ToString(),
                        listenEp.Port,
                        listenEp.TlsMode);
                }
                catch (Exception x) {
                    // Capture the raw configuration values from this specific child node for logging
                    var safeLogPayload = new {
                        HostName = listenEp.HostName,
                        IP = listenEp.IP.ToString(),
                        Port = listenEp.Port,
                        TlsMode = listenEp.TlsMode,
                        CertPassword = string.IsNullOrEmpty(listenEp.CertPassword) ? "[NOT SET]" : "[REDACTED]"
                    };

                    _logger.LogError(x, 
                        "CRITICAL: Failed to initialize SMTP listener endpoint. " +
                        "Offending Config: {EndpointJson} | Reason: {Error}", 
                        JsonSerializer.Serialize(safeLogPayload), x.Message);
                }
            }
            
            _smtpServer.SessionIdleTimeout = settings.SessionIdleTimeout;
            _smtpServer.MaxConnections = settings.MaxConnections;
            _smtpServer.MaxConnectionsPerIP = settings.MaxConnectionsPerIP;
            _smtpServer.MaxMessageSize = (int)Math.Min(settings.MaxMessageSize, int.MaxValue);
            _smtpServer.ListenEndpoints = smtpEndpoints.ToArray();
            _smtpServer.Start();

            _logger.LogInformation("SMTP server started.");

            return Task.CompletedTask;
        }

        #endregion

        #region method StopAsync

        /// <summary>
        /// Stops the SMTP server listener while allowing active sessions to finish gracefully.
        /// </summary>
        /// <param name="cancellationToken">A token that signals when the stop operation should be canceled.</param>
        /// <returns>A completed <see cref="Task"/> once the SMTP server listener has stopped.</returns>
        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (_smtpServer.IsRunning) {
                _smtpServer.Stop();
                _logger.LogInformation("SMTP server stopped.");
            }

            return Task.CompletedTask;
        }

        #endregion


        #region method VerifyRecipientWithSmartHostAsync

        /// <summary>
        /// Performs a live SMTP recipient verification callout (EHLO -> MAIL FROM -> RCPT TO -> QUIT)
        /// against the configured Smart Host and returns the downstream SMTP response.
        /// </summary>
        private async Task<SMTP_ServerResponse> VerifyRecipientWithSmartHostAsync(
            SMTP_t_MailFrom mailFrom,
            SMTP_t_RcptTo rcptTo,
            SmtpRelaySettings relaySettings,
            CancellationToken cancellationToken)
        {
            var smartHost = relaySettings.SmartHost;
            if (smartHost == null || !smartHost.Enabled || string.IsNullOrWhiteSpace(smartHost.Host)) {
                return new SMTP_ServerResponse(451, new (4, 3, 0), "Gateway smart host is not configured.");
            }

            string normalizedFrom = mailFrom.Address != null ? mailFrom.Address.ToString() : string.Empty;
            string normalizedRcpt = rcptTo.Address.ToString();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));

            try {
                using var client = new SMTP_Client();
                                
                await client.ConnectAsync(
                    null, 
                    smartHost.Host, 
                    smartHost.Port, 
                    AddressFamily.Unspecified, 
                    smartHost.TlsMode.Equals("Implicit", StringComparison.OrdinalIgnoreCase),
                    null);
                await client.EhloHeloAsync(relaySettings.HostName);

                if (!string.IsNullOrWhiteSpace(smartHost.UserName) && !string.IsNullOrWhiteSpace(smartHost.Password)) {
                    await client.AuthAsync(client.AuthGetStrongestMethod(smartHost.UserName, smartHost.Password));
                }

                // Replay original envelope sender (or <> for DSNs)
                await client.MailFromAsync(normalizedFrom, -1);

                // Probe target recipient
                await client.RcptToAsync(normalizedRcpt);

                // 250 / 251 accepted by Smart Host
                var okResponse = new SMTP_ServerResponse(250, new (2, 1, 5), "Recipient OK");
               
                return okResponse;
            }
            catch (SMTP_ClientException smtpEx) {
                // Pass through the exact SMTP status code (4xx or 5xx) and text from the Smart Host
                return smtpEx.ServerResponse;
            }
            catch (Exception ex) {
                _logger.LogWarning(
                    ex,
                    "Gateway Smart Host recipient check failed for '{RcptTo}' via {Host}:{Port}; returning 451 temporary failure.",
                    normalizedRcpt,
                    smartHost.Host,
                    smartHost.Port);

                return new SMTP_ServerResponse(451, new (4, 4, 1), "Downstream mail server temporarily unavailable.");
            }
        }

        #endregion
        
        #region method GetSessions

        /// <summary>
        /// Retrieves a snapshot of all currently active sessions.
        /// </summary>
        /// <returns>
        /// A list of <see cref="SessionsController.SessionDto"/> objects representing each active session and its current state.
        /// </returns>
        public List<SessionsController.SessionDto> GetSessions()
        {
            var retValue = new List<SessionsController.SessionDto>();
            try{
                foreach(var session in _smtpServer!.Sessions.ToArray()) {
                    try {
                        retValue.Add(new SessionsController.SessionDto(
                            session.ID,
                            "SMTP",
                            session.RemoteEndPoint.ToString(),
                            session.LocalEndPoint.ToString(),
                            session.IsSecureConnection,
                            session.IsAuthenticated,
                            session.AuthenticatedUserIdentity?.Name,
                            session.StatusText,
                            session.ConnectTime,
                            session.LastActivity
                        ));
                    }
                    catch {
                    }
                }
            }
            catch {
            }

            return retValue;
        }

        #endregion

        #region method DisconnectSession

        /// <summary>
        /// Disconnects an active session identified by its session ID.
        /// </summary>
        /// <param name="id">The unique identifier of the session to disconnect.</param>
        public void DisconnectSession(string id)
        {
            try{
                _smtpServer!.Sessions[id].Disconnect();
            }
            catch {
            }
        }

        #endregion

        
        #region static method IsLanOrLocalIp

        /// <summary>
        /// Determines whether the specified IP address belongs to a local loopback
        /// or a private local area network (LAN) range (such as RFC 1918 private blocks or link-local addresses).
        /// </summary>
        /// <param name="ip">The <see cref="IPAddress"/> to evaluate.</param>
        /// <returns>
        /// <c>true</c> if the IP address is a loopback, private IPv4, or local IPv6 address; otherwise, <c>false</c>.
        /// </returns>
        private static bool IsLanOrLocalIp(IPAddress ip)
        {
            if (ip == null) return false;

            // Handle IPv4 mapped to IPv6 (e.g., ::ffff:127.0.0.1)
            if(ip.IsIPv4MappedToIPv6){
                ip = ip.MapToIPv4();
            }

            // Loopback (127.0.0.1 / ::1)
            if(IPAddress.IsLoopback(ip)){
                return true;
            }

            byte[] bytes = ip.GetAddressBytes();

            // IPv4 Private Ranges (RFC 1918 & Link-Local)
            if(ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork){
                // 10.0.0.0/8
                if (bytes[0] == 10) return true;
        
                // 172.16.0.0/12 (172.16.0.0 - 172.31.255.255)
                if (bytes[0] == 172 && (bytes[1] >= 16 && bytes[1] <= 31)) return true;
        
                // 192.168.0.0/16
                if (bytes[0] == 192 && bytes[1] == 168) return true;
        
                // 169.254.0.0/16 (Link-Local / APIPA)
                if (bytes[0] == 169 && bytes[1] == 254) return true;
            }
            // IPv6 Private / Local Ranges
            else if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6){
                // Unique Local Addresses (fc00::/7)
                if ((bytes[0] & 0xfe) == 0xfc) return true;
        
                // Link-Local Addresses (fe80::/10)
                if ((bytes[0] == 0xfe) && ((bytes[1] & 0xc0) == 0x80)) return true;
            }

            return false;
        }

        #endregion
    }
}
