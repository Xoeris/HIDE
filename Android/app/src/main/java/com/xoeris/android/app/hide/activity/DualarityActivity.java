package com.xoeris.android.app.hide.activity;

import android.os.Bundle;
import android.view.View;

import androidx.core.view.WindowCompat;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.fragment.DualarityFragment;

import xime.ui.activity.Activity;
import xime.ui.menu.HeaderMenu;

public class DualarityActivity extends Activity {

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        if (getSupportActionBar() != null) getSupportActionBar().hide();

        setContentView(R.layout.activity_home);

        HeaderMenu header = findViewById(R.id.headerAction);
        if (header != null) {
            header.setTitle("Dualarity");
        }


        View bottomBar = findViewById(R.id.staticBottomContainer);
        if (bottomBar != null) {
            bottomBar.setVisibility(View.GONE);
        }

        if (getSupportFragmentManager().findFragmentById(R.id.nav_host_fragment) == null) {
            getSupportFragmentManager().beginTransaction()
                    .replace(R.id.nav_host_fragment, new DualarityFragment())
                    .commit();
        }
    }
}
