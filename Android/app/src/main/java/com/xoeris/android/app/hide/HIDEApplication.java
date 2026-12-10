package com.xoeris.android.app.hide;

import android.app.Application;
import com.xoeris.android.app.hide.manager.ThemeManager;

/**
 * HIDE Application Core (Xoeris Mobile).
 */
public class HIDEApplication extends Application {

    private static HIDEApplication instance;

    @Override
    public void onCreate() {
        super.onCreate();
        instance = this;
        // Restore the same Light / Dark / System preference used by APEX.
        ThemeManager.getInstance(this).applyTheme();
        xime.ui.tablet.TabletModeManager.configure(
                this,
                "HIDE",
                com.xoeris.android.app.hide.activity.HomeActivity.class,
                new Class<?>[]{
                        com.xoeris.android.app.hide.activity.EditorActivity.class,
                        com.xoeris.android.app.hide.activity.TerminalActivity.class,
                        com.xoeris.android.app.hide.activity.DualarityActivity.class,
                        com.xoeris.android.app.hide.activity.AureviaWebActivity.class
                }
        );
    }

    public static HIDEApplication getInstance() {
        return instance;
    }
}

