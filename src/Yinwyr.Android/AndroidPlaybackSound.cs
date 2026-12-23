using Android.Content;
using Android.Media;

namespace Yinwyr.Android;

// Holds the sound while something plays. A call, another app or unplugged headphones interrupt it,
// so that nothing goes on over the loudspeaker for everyone to hear.
// Never disposed: a callback that is already on its way must still find this object.
internal sealed class AndroidPlaybackSound : BroadcastReceiver, AudioManager.IOnAudioFocusChangeListener
{
    private readonly Context context;
    private readonly AudioManager manager;
    private readonly AudioFocusRequestClass request;
    private readonly Action interrupted;
    private readonly object gate = new();
    private bool held;

    public AndroidPlaybackSound(Context context, AudioFocus kind, AudioAttributes attributes, Action interrupted)
    {
        this.context = context;
        this.interrupted = interrupted;
        manager = (AudioManager?)context.GetSystemService(Context.AudioService)
            ?? throw new InvalidOperationException("The audio service is unavailable.");
        using var builder = new AudioFocusRequestClass.Builder(kind);
        builder.SetAudioAttributes(attributes);
        builder.SetOnAudioFocusChangeListener(this);
        request = builder.Build() ?? throw new InvalidOperationException("Audio focus is unavailable.");
    }

    // False while a phone call or another app keeps the sound for itself.
    public bool TryHold()
    {
        lock (gate)
        {
            if (held) return true;
            if (manager.RequestAudioFocus(request) != AudioFocusRequest.Granted) return false;
            try
            {
                using var unplugged = new IntentFilter(AudioManager.ActionAudioBecomingNoisy);
                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                    context.RegisterReceiver(this, unplugged, ReceiverFlags.NotExported);
                else
                    context.RegisterReceiver(this, unplugged);
            }
            catch (Java.Lang.Exception)
            {
                manager.AbandonAudioFocusRequest(request);
                return false;
            }
            return held = true;
        }
    }

    public void Release()
    {
        lock (gate)
        {
            if (!held) return;
            held = false;
            context.UnregisterReceiver(this);
            manager.AbandonAudioFocusRequest(request);
        }
    }

    public override void OnReceive(Context? context, Intent? intent) => interrupted();

    public void OnAudioFocusChange(AudioFocus change)
    {
        // Android quietens music by itself and only reports a duckable loss for speech, which can't be followed that way.
        if (change is AudioFocus.Loss or AudioFocus.LossTransient or AudioFocus.LossTransientCanDuck) interrupted();
    }
}
