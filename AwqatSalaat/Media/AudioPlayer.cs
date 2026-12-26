using AwqatSalaat.Helpers;
using AwqatSalaat.Properties;
using Serilog;
using System;
using System.IO;
using System.Windows.Media;

namespace AwqatSalaat.Media
{
    internal static class AudioPlayer
    {
        private static readonly MediaPlayer s_mediaPlayer = new MediaPlayer();
        private static AudioPlayerSession s_currentSession;

        public static AudioPlayerSession CurrentSession => s_currentSession;

        public static event Action Started;
        public static event Action Stopped;

        static AudioPlayer()
        {
            Settings.Realtime.PropertyChanged += Settings_PropertyChanged;
        }

        public static bool Play(AudioPlayerSession session)
        {
            Stop();

            Log.Information($"Requested to play an audio (tag: {session.Tag})");
            Log.Debug("Audio session: {@session}", session);

            var absolutePath = FileHelper.AbsolutePath(session.File);

            if (File.Exists(absolutePath))
            {
                s_mediaPlayer.MediaEnded += MediaPlayer_MediaEnded;
                s_mediaPlayer.MediaFailed += MediaPlayer_MediaFailed;
                s_mediaPlayer.Open(new Uri(absolutePath));
                s_mediaPlayer.Position = TimeSpan.Zero;
                s_mediaPlayer.Volume = Settings.Realtime.AudioVolume;
                s_mediaPlayer.Play();
                s_currentSession = session;
                s_currentSession.Ended += Session_Ended;

                Started?.Invoke();

                return true;
            }

            Log.Information("Audio file not found");
            return false;
        }

        private static void Session_Ended() => Stop();

        private static void MediaPlayer_MediaEnded(object sender, EventArgs e)
        {
            if ((s_currentSession?.Loop) == true)
            {
                s_mediaPlayer.Position = TimeSpan.Zero;
            }
            else
            {
                Stop();
            }
        }

        private static void MediaPlayer_MediaFailed(object sender, ExceptionEventArgs e)
        {
            Log.Warning($"Failed to play audio. Error=0x{e.ErrorException.HResult:X2}");
            Stop();
        }

        private static void Stop()
        {
            if (s_currentSession != null)
            {
                Log.Information($"Stopping audio (tag: {s_currentSession.Tag})");
                s_currentSession.Ended -= Session_Ended;
                s_currentSession.End();
                s_currentSession = null;
                s_mediaPlayer.MediaEnded -= MediaPlayer_MediaEnded;
                s_mediaPlayer.MediaFailed -= MediaPlayer_MediaFailed;
                s_mediaPlayer.Close();

                Stopped?.Invoke();
            }
        }

        private static void Settings_PropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(Settings.AudioVolume))
            {
                try
                {
                    if (s_currentSession != null)
                    {
                        s_mediaPlayer.Volume = Settings.Realtime.AudioVolume;
                    }

                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to change audio volume");
                }
            }
        }
    }
}
