package com.xoeris.android.app.hide.fragment;

import android.graphics.Color;
import android.os.Bundle;
import android.view.Gravity;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;

import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.fragment.app.Fragment;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.activity.HomeActivity;
import com.xoeris.android.app.hide.terminal.TerminalManager;

import xime.terminal.session.TerminalSession;
import xime.terminal.view.TerminalView;
import xime.ui.layout.LinearLayout;
import xime.ui.view.TextView;

public class TerminalFragment extends Fragment implements TerminalSession.SessionCallback {

    private TerminalView terminalView;
    private LinearLayout extraKeysRow1, extraKeysRow2;
    private TerminalSession terminalSession;
    private View topSpacer;
    private View bottomSpacer;

    @Nullable
    @Override
    public View onCreateView(@NonNull LayoutInflater inflater, @Nullable ViewGroup container, @Nullable Bundle savedInstanceState) {
        return inflater.inflate(R.layout.fragment_terminal, container, false);
    }

    @Override
    public void onViewCreated(@NonNull View view, @Nullable Bundle savedInstanceState) {
        super.onViewCreated(view, savedInstanceState);

        terminalView = view.findViewById(R.id.terminal_view);
        extraKeysRow1 = view.findViewById(R.id.extra_keys_row1);
        extraKeysRow2 = view.findViewById(R.id.extra_keys_row2);
        topSpacer = view.findViewById(R.id.terminal_top_spacer);
        bottomSpacer = view.findViewById(R.id.terminal_bottom_spacer);

        if (getActivity() instanceof HomeActivity) {
            ((HomeActivity) getActivity()).onFragmentAttached("Terminal", view.findViewById(R.id.nested_scroll_terminal), null);
        }

        setupTerminal();
        setupExtraKeys();
        setupLayoutAdjustments(view);
    }

    private void setupLayoutAdjustments(View root) {
        root.getViewTreeObserver().addOnGlobalLayoutListener(() -> {
            if (getActivity() instanceof HomeActivity) {
                HomeActivity activity = (HomeActivity) getActivity();
                if (topSpacer != null && activity.getHeaderAction() != null) {
                    int headerHeight = activity.getHeaderAction().getReservedHeight();
                    int targetTop = headerHeight + dpToPx(36);
                    if (topSpacer.getHeight() != targetTop) {
                        ViewGroup.LayoutParams lp = topSpacer.getLayoutParams();
                        lp.height = targetTop;
                        topSpacer.setLayoutParams(lp);
                    }
                }
                View bottomNav = activity.findViewById(R.id.bottom_navigation);
                if (bottomNav != null && bottomSpacer != null) {
                    int navHeight = bottomNav.getHeight();
                    int targetBottom = (navHeight > 0 ? navHeight : dpToPx(64)) + dpToPx(8);
                    if (bottomSpacer.getHeight() != targetBottom) {
                        ViewGroup.LayoutParams lp = bottomSpacer.getLayoutParams();
                        lp.height = targetBottom;
                        bottomSpacer.setLayoutParams(lp);
                    }
                }
            }
        });
    }

    private void setupTerminal() {
        TerminalManager manager = TerminalManager.getInstance(requireContext());
        String shell = "/system/bin/sh";
        String home = requireActivity().getFilesDir().getAbsolutePath();
        String[] env = {
                "PATH=/system/bin:/system/xbin:/vendor/bin",
                "HOME=" + home,
                "TERM=xterm-256color"
        };

        manager.ensureSession(shell, home, new String[]{shell, "-i"}, env, 24, 80, session -> {
            if (getActivity() == null) return;
            getActivity().runOnUiThread(() -> attachSession(session));
        });
    }

    private void attachSession(TerminalSession session) {
        this.terminalSession = session;
        if (terminalView != null && session != null) {
            terminalView.attachSession(session);
        }
    }

    private void setupExtraKeys() {
        if (extraKeysRow1 == null || extraKeysRow2 == null) return;
        extraKeysRow1.removeAllViews();
        extraKeysRow2.removeAllViews();

        addKey(extraKeysRow1, "ESC", "\033");
        addKey(extraKeysRow1, "/", "/");
        addKey(extraKeysRow1, "-", "-");
        addKey(extraKeysRow1, "HOME", "\033[H");
        addKey(extraKeysRow1, "↑", "\033[A");
        addKey(extraKeysRow1, "END", "\033[F");
        addKey(extraKeysRow1, "PGUP", "\033[5~");

        addKey(extraKeysRow2, "TAB", "\t");
        addKey(extraKeysRow2, "CTRL", "");
        addKey(extraKeysRow2, "ALT", "");
        addKey(extraKeysRow2, "←", "\033[D");
        addKey(extraKeysRow2, "↓", "\033[B");
        addKey(extraKeysRow2, "→", "\033[C");
        addKey(extraKeysRow2, "PGDN", "\033[6~");
    }

    private void addKey(LinearLayout row, String label, String sequence) {
        if (getContext() == null) return;
        TextView btn = new TextView(getContext());
        btn.setText(label);
        btn.setTextColor(Color.WHITE);
        btn.setGravity(Gravity.CENTER);
        btn.setTextSize(13);
        btn.setTypeface(android.graphics.Typeface.MONOSPACE);

        android.widget.LinearLayout.LayoutParams lp = new android.widget.LinearLayout.LayoutParams(0, -1, 1.0f);
        btn.setLayoutParams(lp);

        btn.setOnClickListener(v -> {
            if (terminalSession != null && !sequence.isEmpty()) {
                terminalSession.write(sequence);
            }
        });

        row.addView(btn);
    }

    private int dpToPx(int dp) {
        return Math.round(dp * getResources().getDisplayMetrics().density);
    }

    @Override
    public void onSessionUpdated() {}

    @Override
    public void onSessionClosed(int exitCode) {}

    @Override
    public void onTitleChanged(String title) {}

    @Override
    public void onBell() {}

    @Override
    public void onColorsChanged() {}
}
