package com.xoeris.android.app.hide.terminal;

import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.os.IBinder;

import com.xoeris.android.app.hide.service.TerminalService;

import java.util.ArrayList;
import java.util.List;

import xime.terminal.session.TerminalSession;

public class TerminalManager {

    private static TerminalManager sInstance;
    private final Context mContext;
    private TerminalService mService;
    private boolean mIsBound = false;

    public interface SessionReadyListener {
        void onSessionReady(TerminalSession session);
    }

    private final List<SessionReadyListener> mPendingListeners = new ArrayList<>();
    private PendingSessionParams mPendingSession;

    private static class PendingSessionParams {
        String cmd, cwd;
        String[] args, env;
        int rows, cols;
    }

    private final ServiceConnection mConnection = new ServiceConnection() {
        @Override
        public void onServiceConnected(ComponentName name, IBinder service) {
            TerminalService.TerminalBinder binder = (TerminalService.TerminalBinder) service;
            mService = binder.getService();
            mIsBound = true;

            if (mPendingSession != null && mService.getSession() == null) {
                TerminalSession session = new TerminalSession(
                        mPendingSession.cmd, mPendingSession.args,
                        mPendingSession.env, mPendingSession.cwd,
                        mPendingSession.rows, mPendingSession.cols, 2000, null);
                mService.setSession(session);
                mPendingSession = null;
            }

            TerminalSession session = mService.getSession();
            if (session != null) {
                for (SessionReadyListener listener : mPendingListeners) {
                    listener.onSessionReady(session);
                }
                mPendingListeners.clear();
            }
        }

        @Override
        public void onServiceDisconnected(ComponentName name) {
            mService = null;
            mIsBound = false;
        }
    };

    public static synchronized TerminalManager getInstance(Context context) {
        if (sInstance == null) {
            sInstance = new TerminalManager(context.getApplicationContext());
        }
        return sInstance;
    }

    private TerminalManager(Context context) {
        mContext = context;
        bindService();
    }

    private void bindService() {
        Intent intent = new Intent(mContext, TerminalService.class);
        mContext.startService(intent);
        mContext.bindService(intent, mConnection, Context.BIND_AUTO_CREATE);
    }

    public void ensureSession(String cmd, String cwd, String[] args, String[] env,
                              int rows, int cols, SessionReadyListener listener) {
        if (mService != null) {
            TerminalSession session = mService.getSession();
            if (session == null) {
                session = new TerminalSession(cmd, args, env, cwd, rows, cols, 2000, null);
                mService.setSession(session);
            }
            if (listener != null) listener.onSessionReady(session);
        } else {
            if (mPendingSession == null) {
                mPendingSession = new PendingSessionParams();
                mPendingSession.cmd = cmd;
                mPendingSession.cwd = cwd;
                mPendingSession.args = args;
                mPendingSession.env = env;
                mPendingSession.rows = rows;
                mPendingSession.cols = cols;
            }
            if (listener != null) mPendingListeners.add(listener);
            if (!mIsBound) bindService();
        }
    }
}
