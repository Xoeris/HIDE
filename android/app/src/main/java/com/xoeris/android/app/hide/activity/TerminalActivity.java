package com.xoeris.android.app.hide.activity;

import android.os.Bundle;
import android.view.View;

import androidx.annotation.NonNull;
import androidx.core.graphics.Insets;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowCompat;
import androidx.core.view.WindowInsetsCompat;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.fragment.TerminalFragment;

import xime.ui.activity.Activity;
import xime.ui.menu.HeaderMenu;

public class TerminalActivity extends Activity {

    private HeaderMenu headerAction;

    @Override
    protected void onCreate(@NonNull Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        if (getSupportActionBar() != null) getSupportActionBar().hide();

        setContentView(R.layout.activity_home);

        headerAction = findViewById(R.id.headerAction);
        View root = findViewById(R.id.main_layout);
        View bottomContainer = findViewById(R.id.staticBottomContainer);
        if (bottomContainer != null) {
            bottomContainer.setVisibility(View.GONE);
        }

        if (headerAction != null) {
            headerAction.setTitle("HIDE Terminal");
            headerAction.setTitleColor(android.graphics.Color.WHITE);
            headerAction.setBackgroundColor(android.graphics.Color.BLACK);
        }


        ViewCompat.setOnApplyWindowInsetsListener(root, (v, windowInsets) -> {
            Insets systemBars = windowInsets.getInsets(WindowInsetsCompat.Type.systemBars());
            Insets ime = windowInsets.getInsets(WindowInsetsCompat.Type.ime());

            int bottomPadding = Math.max(systemBars.bottom, ime.bottom);
            root.setPadding(0, 0, 0, bottomPadding);

            return WindowInsetsCompat.CONSUMED;
        });

        if (getSupportFragmentManager().findFragmentById(R.id.nav_host_fragment) == null) {
            getSupportFragmentManager().beginTransaction()
                    .replace(R.id.nav_host_fragment, new TerminalFragment())
                    .commit();
        }
    }
}
