package com.xoeris.android.app.hide.activity;

import android.content.Intent;
import android.graphics.Typeface;

import java.util.Arrays;
import java.util.List;

import xime.ui.onboarding.GuideScreen;
import xime.ui.onboarding.GuideScreen;
import xime.ui.onboarding.GuideScreen;
import xime.ui.onboarding.XoerisGuideActivity;

/** HIDE's first run: 9 pages in HIDE's own shapes, permissions asked from the page that explains them. */
public class OnboardingActivity extends XoerisGuideActivity {
    @Override
    protected int accent() {
        return 0xFF32F18A;
    }

    @Override
    protected Look look() {
        return new Look(Edge.TERMINAL, Marks.PROMPT, 3, Typeface.MONOSPACE, 0xFF111A15);
    }

    @Override
    protected Intent next() {
        return xime.ui.auth.XoerisAuthActivity.gateIntent(this, com.xoeris.android.app.hide.activity.HomeActivity.class, "HIDE");
    }

    @Override
    protected List<Page> pages() {
        return Arrays.asList(
                new Page("Welcome to HIDE",
                        "A real code editor that fits in your hand."),
                new Page("Explore your project",
                        "Open folders and switch between files without losing your place."),
                new Page("Write comfortably",
                        "Syntax colours and an editor built for touch."),
                new Page("Terminal included",
                        "Build and run from the same window."),
                new Page("Preview the web",
                        "Check your pages in the built-in browser."),
                new Page("Ask the assistant",
                        "Get help with the code in front of you."),
                Page.ask(FILES, "Open your projects",
                        "HIDE needs All files access to read and save code anywhere on your phone."),
                Page.ask(NOTIFICATIONS, "Long tasks",
                        "Hear about builds and downloads when they end."),
                new Page("Start coding",
                        "Open a folder and go."));
    }

    @Override
    protected void draw(GuideScreen s, int page) {
        switch (page) {
            case 0:
                s.hero(xime.R.drawable.xoeris_edit, "HIDE", "Code on your phone");
                s.code("main.cpp", new String[]{"int main() {", "  puts(\"hello\");", "}"}, "int");
                break;
            case 1:
                s.top(xime.R.drawable.xoeris_documents, "my-project", xime.R.drawable.xoeris_plus);
                s.row(xime.R.drawable.xoeris_documents, "src", "4 files", null);
                s.row(xime.R.drawable.xoeris_edit, "main.py", "Python", "2 KB");
                s.row(xime.R.drawable.xoeris_edit, "index.html", "HTML", "5 KB");
                s.row(xime.R.drawable.xoeris_information, "README.md", "Markdown", "1 KB");
                break;
            case 2:
                s.top(xime.R.drawable.xoeris_edit, "greet.py", xime.R.drawable.xoeris_play_arrow);
                s.code("greet.py", new String[]{"def greet(name):", "    if name:", "        print(\"Hi\", name)", "        return True", "    return False"}, "def", "if", "return", "print");
                s.actions(new int[]{xime.R.drawable.xoeris_content_copy, xime.R.drawable.xoeris_search, xime.R.drawable.xoeris_replay, xime.R.drawable.xoeris_guide_check}, new String[]{"Copy", "Find", "Undo", "Save"});
                break;
            case 3:
                s.top(xime.R.drawable.xoeris_tune, "Terminal", xime.R.drawable.xoeris_plus);
                s.terminal("$ make run", "g++ main.cpp -o app", "linking...", "done in 2.1s", "$ ./app", "hello", "$ _");
                break;
            case 4:
                s.top(xime.R.drawable.xoeris_guide_globe, "localhost:8080", xime.R.drawable.xoeris_refresh);
                s.video(2, "Live preview  •  index.html");
                break;
            case 5:
                s.top(xime.R.drawable.xoeris_ai_sparkle, "Assistant", 0);
                s.row(xime.R.drawable.xoeris_person, "Why does this crash?", "You", null);
                s.code("answer", new String[]{"index is off by one", "for i in range(len(a)):", "    print(a[i])"}, "for", "in", "print");
                break;
            case 6:
                s.top(xime.R.drawable.xoeris_documents, "Open a project", 0);
                s.row(xime.R.drawable.xoeris_documents, "my-project", "Internal storage", null);
                s.row(xime.R.drawable.xoeris_documents, "website", "Downloads", null);
                s.row(xime.R.drawable.xoeris_add, "New project", "Start from a template", null);
                break;
            case 7:
                s.notice(xime.R.drawable.xoeris_bell, "HIDE", "Build finished", "app-release.apk is ready");
                s.progress("Indexing project", 81);
                s.terminal("$ gradle build", "BUILD SUCCESSFUL");
                break;
            case 8:
                s.hero(xime.R.drawable.xoeris_guide_check, "Start coding", "Everything is set up");
                break;
            default:
                break;
        }
    }
}
