package com.xoeris.android.app.hide.activity;

import android.os.Bundle;
import android.view.View;
import android.webkit.WebChromeClient;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;

import androidx.core.view.WindowCompat;

import com.xoeris.android.app.hide.R;

import xime.ui.activity.Activity;
import xime.ui.menu.HeaderMenu;

public class AureviaWebActivity extends Activity {

    private WebView webView;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        if (getSupportActionBar() != null) getSupportActionBar().hide();

        setContentView(R.layout.activity_home);

        HeaderMenu header = findViewById(R.id.headerAction);
        if (header != null) {
            header.setTitle("Aurevia Web Preview");
        }


        View bottomBar = findViewById(R.id.staticBottomContainer);
        if (bottomBar != null) {
            bottomBar.setVisibility(View.GONE);
        }

        webView = new WebView(this);
        WebSettings settings = webView.getSettings();
        settings.setJavaScriptEnabled(true);
        settings.setDomStorageEnabled(true);
        settings.setAllowFileAccess(true);

        webView.setWebViewClient(new WebViewClient());
        webView.setWebChromeClient(new WebChromeClient());

        String targetUrl = getIntent().getStringExtra("extra_url");
        if (targetUrl == null || targetUrl.isEmpty()) {
            targetUrl = "http://localhost:5173";
        }
        webView.loadUrl(targetUrl);

        androidx.fragment.app.FragmentContainerView container = findViewById(R.id.nav_host_fragment);
        if (container != null) {
            container.addView(webView, new android.widget.FrameLayout.LayoutParams(
                    android.widget.FrameLayout.LayoutParams.MATCH_PARENT,
                    android.widget.FrameLayout.LayoutParams.MATCH_PARENT
            ));
        }
    }

    @Override
    protected void onDestroy() {
        if (webView != null) {
            webView.destroy();
        }
        super.onDestroy();
    }
}
