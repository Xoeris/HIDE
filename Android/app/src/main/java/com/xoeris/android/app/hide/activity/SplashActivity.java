package com.xoeris.android.app.hide.activity;

import android.animation.ValueAnimator;
import android.content.Intent;
import android.os.Bundle;
import android.view.animation.AccelerateDecelerateInterpolator;
import android.widget.ProgressBar;
import xime.ui.view.TextView;

import androidx.appcompat.app.AppCompatActivity;

import com.xoeris.android.app.hide.R;

public class SplashActivity extends AppCompatActivity {

    private TextView tvStatus;
    private ProgressBar progressBar;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        setContentView(R.layout.activity_splash);

        tvStatus = findViewById(R.id.tv_splash_status);
        progressBar = findViewById(R.id.splash_progress);

        startLoadingAnimation();
    }

    private void startLoadingAnimation() {
        ValueAnimator animator = ValueAnimator.ofInt(0, 100);
        animator.setDuration(1200);
        animator.setInterpolator(new AccelerateDecelerateInterpolator());
        animator.addUpdateListener(animation -> {
            int progress = (int) animation.getAnimatedValue();
            if (progressBar != null) {
                progressBar.setProgress(progress);
            }
            updateStatus(progress);
        });

        animator.addListener(new android.animation.AnimatorListenerAdapter() {
            @Override
            public void onAnimationEnd(android.animation.Animator animation) {
                navigateToHome();
            }
        });

        animator.start();
    }

    private void updateStatus(int progress) {
        if (tvStatus == null) return;
        if (progress < 25) {
            tvStatus.setText("Initializing workspace engine…");
        } else if (progress < 50) {
            tvStatus.setText("Connecting editor services…");
        } else if (progress < 75) {
            tvStatus.setText("Warming up Assistant AI…");
        } else {
            tvStatus.setText("Ready.");
        }
    }

    private void navigateToHome() {
        Intent intent = new Intent(this, HomeActivity.class);
        if (!xime.ui.onboarding.XoerisGuideActivity.seen(this)) {
            startActivity(new android.content.Intent(this, com.xoeris.android.app.hide.activity.OnboardingActivity.class));
            finish();
            return;
        }
        startActivity(xime.ui.auth.XoerisAuthActivity.gateIntent(this, HomeActivity.class, "HIDE"));
        finish();
    }
}
