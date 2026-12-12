package com.xoeris.android.app.hide.activity;

import android.app.Activity;

import java.util.Arrays;
import java.util.List;

import xime.ui.onboarding.XoerisGuideActivity;

/** HIDE's first run: 9 pages, with each permission asked from the page that explains it. */
public class OnboardingActivity extends XoerisGuideActivity {
    @Override
    protected int accent() {
        return 0xFF4C8DFF;
    }

    @Override
    protected Class<? extends Activity> home() {
        return SplashActivity.class;
    }

    @Override
    protected List<Page> pages() {
        return Arrays.asList(
                new Page(CODE, "Welcome to HIDE",
                        "A real code editor that fits in your hand."),
                new Page(LIST, "Explore your project",
                        "Open folders and switch between files without losing your place."),
                new Page(CODE, "Write comfortably",
                        "Syntax colours and an editor built for touch."),
                new Page(WAVE, "Terminal included",
                        "Build and run from the same window."),
                new Page(BROWSER, "Preview the web",
                        "Check your pages in the built-in browser."),
                new Page(ALERT, "Ask the assistant",
                        "Get help with the code in front of you."),
                Page.ask(FILES, "Open your projects",
                        "HIDE needs All files access to read and save code anywhere on your phone."),
                Page.ask(NOTIFICATIONS, "Long tasks",
                        "Hear about builds and downloads when they end."),
                new Page(DONE, "Start coding",
                        "Open a folder and go."));
    }
}
