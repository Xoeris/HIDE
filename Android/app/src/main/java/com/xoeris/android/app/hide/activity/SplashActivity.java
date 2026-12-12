package com.xoeris.android.app.hide.activity;

import android.os.Bundle;
import androidx.appcompat.app.AppCompatActivity;
import xime.ui.onboarding.IconSplash;

public class SplashActivity extends AppCompatActivity {
    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        IconSplash.show(this, OnboardingActivity.class);
    }
}
