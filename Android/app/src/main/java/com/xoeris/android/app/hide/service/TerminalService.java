package com.xoeris.android.app.hide.service;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Intent;
import android.os.Binder;
import android.os.Build;
import android.os.IBinder;

import androidx.core.app.NotificationCompat;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.activity.SplashActivity;

import xime.terminal.session.TerminalSession;

public class TerminalService extends Service {

    private static final String CHANNEL_ID = "hide_terminal_channel";
    private static final int NOTIFICATION_ID = 2026;
    public static final String ACTION_STOP_SESSION = "com.xoeris.android.app.hide.STOP_SESSION";

    private TerminalSession mSession;
    private final IBinder mBinder = new TerminalBinder();

    public class TerminalBinder extends Binder {
        public TerminalService getService() {
            return TerminalService.this;
        }
    }

    @Override
    public void onCreate() {
        super.onCreate();
        createNotificationChannel();
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent != null && ACTION_STOP_SESSION.equals(intent.getAction())) {
            stopSession();
            return START_NOT_STICKY;
        }

        startForeground(NOTIFICATION_ID, createNotification());
        return START_STICKY;
    }

    private void stopSession() {
        if (mSession != null) {
            mSession.close();
            mSession = null;
        }
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.N) {
            stopForeground(STOP_FOREGROUND_REMOVE);
        } else {
            stopForeground(true);
        }
        stopSelf();
    }

    public TerminalSession getSession() {
        return mSession;
    }

    public void setSession(TerminalSession session) {
        this.mSession = session;
    }

    @Override
    public void onTimeout(int startId) {
        stopSession();
    }

    @Override
    public void onTimeout(int startId, int fgsType) {
        stopSession();
    }

    @Override
    public IBinder onBind(Intent intent) {
        return mBinder;
    }

    private void createNotificationChannel() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
            NotificationChannel channel = new NotificationChannel(
                    CHANNEL_ID,
                    "HIDE Terminal Service",
                    NotificationManager.IMPORTANCE_LOW
            );
            channel.setDescription("Keeps HIDE terminal session active in the background");
            NotificationManager manager = getSystemService(NotificationManager.class);
            if (manager != null) {
                manager.createNotificationChannel(channel);
            }
        }
    }

    private Notification createNotification() {
        Intent notificationIntent = new Intent(this, SplashActivity.class);
        PendingIntent pendingIntent = PendingIntent.getActivity(
                this, 0, notificationIntent,
                PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT
        );

        Intent stopIntent = new Intent(this, TerminalService.class);
        stopIntent.setAction(ACTION_STOP_SESSION);
        PendingIntent stopPendingIntent = PendingIntent.getService(
                this, 1, stopIntent,
                PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT
        );

        return new NotificationCompat.Builder(this, CHANNEL_ID)
                .setContentTitle("HIDE Terminal")
                .setContentText("Background Terminal session running")
                .setSmallIcon(R.drawable.ic_terminal)
                .setColor(0xFF32F18A)
                .setContentIntent(pendingIntent)
                .addAction(R.drawable.ic_close, "Exit Session", stopPendingIntent)
                .setOngoing(true)
                .build();
    }
}
