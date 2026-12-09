package com.xoeris.android.app.hide.activity;

import android.net.Uri;
import android.os.Bundle;
import android.view.View;

import androidx.activity.OnBackPressedCallback;
import androidx.core.view.WindowCompat;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.core.DocumentManager;
import com.xoeris.android.app.hide.fragment.EditorFragment;

import java.io.File;

import xime.ui.activity.Activity;
import xime.ui.menu.HeaderMenu;
import xime.ui.menu.MainNavigation;

public class EditorActivity extends Activity implements MainNavigation.LeaveGuard {

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        if (getSupportActionBar() != null) getSupportActionBar().hide();

        setContentView(R.layout.activity_home);

        HeaderMenu header = findViewById(R.id.headerAction);
        if (header != null) {
            header.setTitle("Editor");
        }

        // Hide bottom bar and welcome/tab chrome in standalone editor
        View bottomBar = findViewById(R.id.staticBottomContainer);
        if (bottomBar != null) {
            bottomBar.setVisibility(View.GONE);
        }
        View tabStrip = findViewById(R.id.acodeTabStrip);
        if (tabStrip != null) tabStrip.setVisibility(View.GONE);
        View tabDivider = findViewById(R.id.acodeTabDivider);
        if (tabDivider != null) tabDivider.setVisibility(View.GONE);
        View welcomePane = findViewById(R.id.welcomePane);
        if (welcomePane != null) welcomePane.setVisibility(View.GONE);
        View editorPane = findViewById(R.id.editorPane);
        if (editorPane != null) editorPane.setVisibility(View.GONE);
        View quickKeys = findViewById(R.id.quickKeysBar);
        if (quickKeys != null) quickKeys.setVisibility(View.GONE);
        View fragmentHost = findViewById(R.id.nav_host_fragment);
        if (fragmentHost != null) fragmentHost.setVisibility(View.VISIBLE);

        // Check if intent contains a file uri
        Uri data = getIntent().getData();
        if (data != null && data.getPath() != null) {
            File file = new File(data.getPath());
            if (file.exists()) {
                DocumentManager.getInstance().openFile(file);
            }
        }

        getOnBackPressedDispatcher().addCallback(this, new OnBackPressedCallback(true) {
            @Override
            public void handleOnBackPressed() {
                leaveThen(EditorActivity.this::finishAfterTransition);
            }
        });

        if (getSupportFragmentManager().findFragmentById(R.id.nav_host_fragment) == null) {
            getSupportFragmentManager().beginTransaction()
                    .replace(R.id.nav_host_fragment, new EditorFragment())
                    .commit();
        }
    }

    @Override
    public void leaveThen(Runnable leave) {
        DocumentManager.confirmDiscardIfDirty(this, DocumentManager.getInstance().getDirtyDocuments(), leave);
    }
}
