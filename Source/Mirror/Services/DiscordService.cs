using System;
using System.Threading;
using System.Threading.Tasks;

using DiscordRPC;

using Serilog;

using Mirror.Framework;

namespace Mirror.Services;

public class DiscordService : IService
{
    private DiscordRpcClient? _client;
    private bool _isInitialized;

    /* Discord takes a handful of presence updates every twenty seconds and drops the rest, so
     * changes that come quicker than this are held and only the latest one is sent */
    private static readonly TimeSpan SendInterval = TimeSpan.FromSeconds(4);

    private readonly object _gate = new();
    private DateTime _lastSent = DateTime.MinValue;
    private Timer? _heldSend;
    private string? _sentDetails;
    private string? _sentState;
    
    private readonly RichPresence DefaultPresence = new()
    {
        Timestamps = new Timestamps { Start = DateTime.UtcNow },
        Assets = new Assets 
        {
            LargeImageKey = "logo",
            
            SmallImageText = $"{VERSION}",
            SmallImageKey = $"small_image",
        },
        Buttons =
        [
            new Button 
            { 
                Label = "Join",
                Url = DISCORD_LINK 
            },
            new Button 
            { 
                Label = "Support us",
                Url = DONATE_LINK 
            }
        ]
    };
    
    public async void Initialize()
    {
        if (_isInitialized) return;

        await Task.Delay(1000);
        
        try
        {
            _client = new DiscordRpcClient(DISCORD_ACTIVITY_ID);
            
            _isInitialized = true;
            
            _client.OnReady += (_, args) =>
            {
                Log.Information("Discord Rich Presence Started for {Username} ({ID})", args.User.Username, args.User.ID);
                
                Log.Information("Setting presence with {ButtonCount} buttons", DefaultPresence.Buttons?.Length ?? 0);
            };
            
            _client.OnError += (_, args) => 
            {
                Log.Error("Discord Rich Presence Error {Type}: {Message}", 
                    args.Type.ToString(), args.Message);
            };

            _client.OnPresenceUpdate += (_, _) =>
            {
                Log.Information("Presence updated successfully");
            };

            _client.Initialize();
            
            await Task.Delay(500);
            Send();
            
            Log.Information("Button URL: {Url}", DISCORD_LINK);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to initialize Discord Rich Presence");
        }
    }

    public void Deinitialize()
    {
        if (!_isInitialized || _client is null) return;

        try
        {
            var user = _client.CurrentUser;
            if (user is not null)
            {
                Log.Information("Discord Rich Presence Stopped for {Username} ({ID})", user.Username, user.ID);
            }

            _client.Deinitialize();
            _client.Dispose();
            _isInitialized = false;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error during Discord Rich Presence deinitialization");
        }
    }
    
    /* The first line under the app's name, which says which profile is open */
    public void UpdateDetails(string Details)
    {
        lock (_gate) DefaultPresence.Details = Fit(Details);

        Send();
    }

    /* The second line, which says what is being done in it */
    public void UpdateState(string State)
    {
        lock (_gate) DefaultPresence.State = Fit(State);

        Send();
    }

    /* Kept even before Discord is connected, so the presence it starts with is already the current one */
    public string? CurrentState
    {
        get
        {
            lock (_gate) return DefaultPresence.State;
        }
    }

    /* Discord's limit for either line */
    private static string? Fit(string? text) => text is { Length: > 128 } ? text[..128] : text;

    private void Send()
    {
        if (!_isInitialized || _client is null) return;

        lock (_gate)
        {
            if (DefaultPresence.Details == _sentDetails && DefaultPresence.State == _sentState) return;

            var wait = _lastSent + SendInterval - DateTime.UtcNow;

            if (wait > TimeSpan.Zero)
            {
                _heldSend ??= new Timer(_ =>
                {
                    lock (_gate)
                    {
                        _heldSend?.Dispose();
                        _heldSend = null;
                    }

                    Send();
                }, null, wait, Timeout.InfiniteTimeSpan);

                return;
            }

            _sentDetails = DefaultPresence.Details;
            _sentState = DefaultPresence.State;
            _lastSent = DateTime.UtcNow;

            Log.Information("Changing presence to {Details} / {State}", _sentDetails, _sentState);

            _client.SetPresence(DefaultPresence.Clone());
        }
    }
}
