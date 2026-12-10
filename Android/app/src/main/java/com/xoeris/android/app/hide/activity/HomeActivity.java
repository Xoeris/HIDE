package com.xoeris.android.app.hide.activity;

import android.app.AlertDialog;
import android.os.Bundle;
import android.os.Environment;
import android.text.Editable;
import android.text.TextWatcher;
import android.view.View;
import android.widget.EditText;
import android.widget.TextView;
import android.widget.Toast;

import androidx.activity.OnBackPressedCallback;
import androidx.annotation.NonNull;
import androidx.core.graphics.Insets;
import androidx.core.view.ViewCompat;
import androidx.core.view.WindowCompat;
import androidx.core.view.WindowInsetsCompat;
import androidx.fragment.app.Fragment;
import androidx.recyclerview.widget.LinearLayoutManager;
import androidx.recyclerview.widget.RecyclerView;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.adapter.EditorTabAdapter;
import com.xoeris.android.app.hide.core.DocumentManager;
import com.xoeris.android.app.hide.fragment.DualarityFragment;
import com.xoeris.android.app.hide.fragment.ExplorerFragment;
import com.xoeris.android.app.hide.fragment.AssistantFragment;
import com.xoeris.android.app.hide.fragment.SettingsFragment;
import com.xoeris.android.app.hide.fragment.TerminalFragment;
import com.xoeris.android.app.hide.model.EditorDocument;

import java.io.File;
import java.util.ArrayDeque;
import java.util.Deque;

import xime.ui.activity.Activity;
import xime.ui.menu.FooterMenu;
import xime.ui.menu.HeaderMenu;

/**
 * HIDE for Android — Acode-style IDE layout (Open-File Tab Strip + Welcome/Code Editor
 * + 2-row Quick-Keys Bar) paired with HIDE's native floating glass HeaderMenu & FooterMenu (no sidebar).
 */
public class HomeActivity extends Activity implements DocumentManager.DocumentListener {

    private View rootContainer;
    private HeaderMenu headerAction;
    private FooterMenu bottomNav;
    private View staticBottomContainer;
    private View btnQuickRun;
    private View btnTopOverflow;

    private View acodeTabStrip;
    private View acodeTabDivider;
    private RecyclerView rvTabs;
    private EditorTabAdapter tabAdapter;

    private View welcomePane;
    private View editorPane;
    private View quickKeysBar;
    private View fragmentHost;

    private EditText etCode;
    private TextView tvGutter;
    private boolean isUpdatingText = false;
    private int currentNavId = R.id.nav_home;

    private final Deque<String> undoStack = new ArrayDeque<>();
    private final Deque<String> redoStack = new ArrayDeque<>();
    private String lastSnapshot = "";

    @Override
    protected void onCreate(@NonNull Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        WindowCompat.setDecorFitsSystemWindows(getWindow(), false);
        if (getSupportActionBar() != null) {
            getSupportActionBar().hide();
        }

        setContentView(R.layout.activity_home);

        rootContainer = findViewById(R.id.main_root_container);
        headerAction = findViewById(R.id.headerAction);
        bottomNav = findViewById(R.id.bottom_navigation);
        staticBottomContainer = findViewById(R.id.staticBottomContainer);
        btnQuickRun = null;
        btnTopOverflow = findViewById(R.id.btnTopOverflow);

        acodeTabStrip = findViewById(R.id.acodeTabStrip);
        acodeTabDivider = findViewById(R.id.acodeTabDivider);
        rvTabs = findViewById(R.id.rvEditorTabs);
        welcomePane = findViewById(R.id.welcomePane);
        editorPane = findViewById(R.id.editorPane);
        quickKeysBar = findViewById(R.id.quickKeysBar);
        fragmentHost = findViewById(R.id.nav_host_fragment);

        etCode = findViewById(R.id.etCodeContent);
        tvGutter = findViewById(R.id.tvGutter);

        setupInsets();
        setupHeaderAndFooter();
        setupTabStrip();
        setupWelcomeActions();
        setupEditorAndQuickKeys();
        setupBackNavigation();

        DocumentManager.getInstance().addListener(this);
        bindActiveDocument();
    }

    @Override
    protected void onResume() {
        super.onResume();
        refreshGlassBlur();
    }

    @Override
    protected void onDestroy() {
        super.onDestroy();
        DocumentManager.getInstance().removeListener(this);
    }

    private void refreshGlassBlur() {
        View blurTarget = findViewById(R.id.main_layout);
        if (blurTarget == null) return;
        if (headerAction != null) {
            headerAction.setBlurRootView(blurTarget);
            headerAction.refreshImmediately();
        }
        if (bottomNav != null) {
            bottomNav.setBlurRootView(blurTarget);
            bottomNav.refreshImmediately();
        }
    }

    private int lastSysLeft = 0, lastSysTop = 0, lastSysRight = 0, lastSysBottom = 0, lastImeBottom = 0;

    private void setupInsets() {
        View mainLayout = findViewById(R.id.main_layout);
        ViewCompat.setOnApplyWindowInsetsListener(rootContainer, (v, insets) -> {
            Insets sys = insets.getInsets(WindowInsetsCompat.Type.systemBars());
            Insets ime = insets.getInsets(WindowInsetsCompat.Type.ime());
            lastSysLeft = sys.left;
            lastSysTop = sys.top;
            lastSysRight = sys.right;
            lastSysBottom = sys.bottom;
            lastImeBottom = ime.bottom;
            applyContentClearance(mainLayout);
            return WindowInsetsCompat.CONSUMED;
        });

        if (headerAction != null) {
            headerAction.addOnLayoutChangeListener((v, l, t, r, b, ol, ot, or, ob) -> {
                if ((b - t) != (ob - ot)) {
                    applyContentClearance(mainLayout);
                }
            });
        }
    }

    private void applyContentClearance(View mainLayout) {
        boolean imeVisible = lastImeBottom > lastSysBottom;

        if (staticBottomContainer != null) {
            staticBottomContainer.setVisibility(imeVisible ? View.GONE : View.VISIBLE);
            staticBottomContainer.setPadding(lastSysLeft, 0, lastSysRight, lastSysBottom);
        }

        int headerH = (headerAction != null && headerAction.getHeight() > 0)
                ? headerAction.getHeight()
                : (lastSysTop + dpToPx(56));
        int topClearance = headerH + dpToPx(8);
        int bottomClearance = imeVisible ? lastImeBottom : (lastSysBottom + dpToPx(84));
        if (mainLayout != null) {
            mainLayout.setPadding(lastSysLeft, topClearance, lastSysRight, bottomClearance);
        }
    }

    private void setupHeaderAndFooter() {
        if (headerAction != null) {
            headerAction.setTitle("Welcome");
        }

        if (btnQuickRun != null) {
            btnQuickRun.setOnClickListener(v -> {
                EditorDocument doc = DocumentManager.getInstance().getActiveDocument();
                if (doc == null || doc.isWelcome()) {
                    createNewUntitledFile();
                    return;
                }
                Toast.makeText(this, "Running " + doc.getTitle() + " in HIDE runtime…", Toast.LENGTH_SHORT).show();
            });
        }

        if (btnTopOverflow != null) {
            btnTopOverflow.setOnClickListener(this::showOverflowMenu);
        }

        if (bottomNav != null) {
            bottomNav.setSelectedItemId(R.id.nav_home);
            bottomNav.setOnItemSelectedListener(menuItem -> {
                navigateToTab(menuItem.getItemId());
                return true;
            });
        }
        refreshGlassBlur();
    }

    private void showOverflowMenu(View anchor) {
        EditorDocument active = DocumentManager.getInstance().getActiveDocument();
        boolean isFile = active != null && !active.isWelcome() && fragmentHost.getVisibility() != View.VISIBLE;

        xime.ui.menu.BlurPopupMenu popup = new xime.ui.menu.BlurPopupMenu(this, anchor);
        popup.getMenu().add(0, 1, 0, "New file");
        popup.getMenu().add(0, 2, 1, "Save").setEnabled(isFile);
        popup.getMenu().add(0, 3, 2, "Rename").setEnabled(isFile);
        popup.getMenu().add(0, 4, 3, "File properties").setEnabled(isFile);
        popup.getMenu().add(0, 5, 4, (isFile && active.isReadOnly()) ? "Read only ✓" : "Read only").setEnabled(isFile);
        popup.getMenu().add(0, 6, 5, "Close Right");
        popup.getMenu().add(0, 7, 6, "Close Left");
        popup.getMenu().add(0, 8, 7, "Close Others");
        popup.getMenu().add(0, 9, 8, "Search").setEnabled(isFile);
        popup.getMenu().add(0, 10, 9, "Go to line").setEnabled(isFile);
        popup.getMenu().add(0, 11, 10, "Select all").setEnabled(isFile);
        popup.getMenu().add(0, 12, 11, "Command Palette");

        popup.setOnMenuItemClickListener(item -> {
            DocumentManager dm = DocumentManager.getInstance();
            int idx = dm.getActiveDocumentIndex();
            switch (item.getItemId()) {
                case 1: createNewUntitledFile(); return true;
                case 2: saveActiveDocumentWithPrompt(); return true;
                case 3: promptRenameActiveFile(); return true;
                case 4: showFileProperties(); return true;
                case 5:
                    if (active != null) {
                        active.setReadOnly(!active.isReadOnly());
                        etCode.setEnabled(!active.isReadOnly());
                        Toast.makeText(this, active.isReadOnly() ? "Read only enabled" : "Editable", Toast.LENGTH_SHORT).show();
                    }
                    return true;
                case 6:
                    DocumentManager.confirmDiscardIfDirty(this, dm.getDirtyDocumentsForCloseRight(idx), () -> dm.closeRight(idx));
                    return true;
                case 7:
                    DocumentManager.confirmDiscardIfDirty(this, dm.getDirtyDocumentsForCloseLeft(idx), () -> dm.closeLeft(idx));
                    return true;
                case 8:
                    DocumentManager.confirmDiscardIfDirty(this, dm.getDirtyDocumentsForCloseOthers(idx), () -> dm.closeOthers(idx));
                    return true;
                case 9: promptSearchInFile(); return true;
                case 10: promptGoToLine(); return true;
                case 11:
                    if (etCode != null) etCode.selectAll();
                    return true;
                case 12: showCommandPalette(); return true;
                default: return false;
            }
        });
        popup.show();
    }

    private void setupTabStrip() {
        rvTabs.setLayoutManager(new LinearLayoutManager(this, LinearLayoutManager.HORIZONTAL, false));
        DocumentManager dm = DocumentManager.getInstance();
        tabAdapter = new EditorTabAdapter(dm.getOpenDocuments(), dm.getActiveDocumentIndex(), new EditorTabAdapter.OnTabClickListener() {
            @Override
            public void onTabSelect(int index) {
                hideFragmentPanel();
                dm.setActiveDocumentIndex(index);
            }

            @Override
            public void onTabClose(int index) {
                EditorDocument doc = (index >= 0 && index < dm.getOpenDocuments().size())
                        ? dm.getOpenDocuments().get(index) : null;
                DocumentManager.confirmDiscardIfDirty(HomeActivity.this, doc, () -> dm.closeDocument(index));
            }
        });
        rvTabs.setAdapter(tabAdapter);
        findViewById(R.id.btnNewTab).setOnClickListener(v -> createNewUntitledFile());
    }

    private void setupWelcomeActions() {
        findViewById(R.id.welcomeNewFile).setOnClickListener(v -> createNewUntitledFile());
        findViewById(R.id.welcomeOpenFile).setOnClickListener(v -> selectFooterTab(R.id.nav_explorer));
        findViewById(R.id.welcomeOpenFolder).setOnClickListener(v -> selectFooterTab(R.id.nav_explorer));
        findViewById(R.id.welcomeTerminal).setOnClickListener(v -> selectFooterTab(R.id.nav_terminal));
        findViewById(R.id.welcomeCommandPalette).setOnClickListener(v -> showCommandPalette());
        findViewById(R.id.welcomeSettings).setOnClickListener(v -> selectFooterTab(R.id.nav_settings));
        findViewById(R.id.welcomeAssistant).setOnClickListener(v -> selectFooterTab(R.id.nav_assistant));
        findViewById(R.id.welcomeDualarity).setOnClickListener(v -> showFragmentPanel("Dualarity", new DualarityFragment()));
    }

    private void selectFooterTab(int navId) {
        if (bottomNav != null) {
            bottomNav.setSelectedItemId(navId);
        }
        navigateToTab(navId);
    }

    private void setupEditorAndQuickKeys() {
        etCode.addTextChangedListener(new TextWatcher() {
            @Override public void beforeTextChanged(CharSequence s, int start, int count, int after) {}
            @Override public void onTextChanged(CharSequence s, int start, int before, int count) {
                if (isUpdatingText) return;
                String current = s.toString();
                if (!current.equals(lastSnapshot)) {
                    undoStack.push(lastSnapshot);
                    if (undoStack.size() > 60) undoStack.removeLast();
                    redoStack.clear();
                    lastSnapshot = current;
                }
                EditorDocument doc = DocumentManager.getInstance().getActiveDocument();
                if (doc != null && !doc.isWelcome()) {
                    doc.setContent(current);
                    if (tabAdapter != null) tabAdapter.notifyDataSetChanged();
                }
                updateGutter();
            }
            @Override public void afterTextChanged(Editable s) {}
        });

        findViewById(R.id.qkTab).setOnClickListener(v -> insertAtCursor("    "));
        findViewById(R.id.qkSearch).setOnClickListener(v -> promptSearchInFile());
        findViewById(R.id.qkUndo).setOnClickListener(v -> performUndo());
        findViewById(R.id.qkRedo).setOnClickListener(v -> performRedo());
        findViewById(R.id.qkSave).setOnClickListener(v -> saveActiveDocumentWithPrompt());
        findViewById(R.id.qkEsc).setOnClickListener(v -> etCode.clearFocus());
        findViewById(R.id.qkBraces).setOnClickListener(v -> insertPair("{", "}"));
        findViewById(R.id.qkParens).setOnClickListener(v -> insertPair("(", ")"));
        findViewById(R.id.qkSemi).setOnClickListener(v -> insertAtCursor(";"));
        findViewById(R.id.qkLeft).setOnClickListener(v -> moveCursor(-1));
        findViewById(R.id.qkRight).setOnClickListener(v -> moveCursor(1));
        findViewById(R.id.qkUp).setOnClickListener(v -> moveCursorLine(-1));
        findViewById(R.id.qkDown).setOnClickListener(v -> moveCursorLine(1));
        findViewById(R.id.qkShift).setOnClickListener(v -> insertAtCursor("_"));
        findViewById(R.id.qkCtrl).setOnClickListener(v -> showCommandPalette());
        findViewById(R.id.qkAlt).setOnClickListener(v -> insertAtCursor("->"));
    }

    private void setupBackNavigation() {
        getOnBackPressedDispatcher().addCallback(this, new OnBackPressedCallback(true) {
            @Override
            public void handleOnBackPressed() {
                if (fragmentHost.getVisibility() == View.VISIBLE
                        || editorPane.getVisibility() == View.VISIBLE
                        || currentNavId != R.id.nav_home) {
                    selectFooterTab(R.id.nav_home);
                } else {
                    DocumentManager.confirmDiscardIfDirty(HomeActivity.this,
                            DocumentManager.getInstance().getDirtyDocuments(), () -> {
                                setEnabled(false);
                                getOnBackPressedDispatcher().onBackPressed();
                                setEnabled(true);
                            });
                }
            }
        });
    }

    private void createNewUntitledFile() {
        hideFragmentPanel();
        DocumentManager.getInstance().createNewDocument(null);
        if (bottomNav != null) bottomNav.setSelectedItemId(R.id.nav_editor);
    }

    private void bindActiveDocument() {
        DocumentManager dm = DocumentManager.getInstance();
        EditorDocument active = dm.getActiveDocument();
        if (tabAdapter != null) {
            tabAdapter.setSelectedIndex(dm.getActiveDocumentIndex());
        }

        if (fragmentHost.getVisibility() == View.VISIBLE) {
            return;
        }

        acodeTabStrip.setVisibility(View.VISIBLE);
        acodeTabDivider.setVisibility(View.VISIBLE);

        if (active == null || active.isWelcome()) {
            if (headerAction != null) headerAction.setTitle("Welcome");
            if (btnQuickRun != null) btnQuickRun.setVisibility(View.GONE);
            welcomePane.setVisibility(View.VISIBLE);
            editorPane.setVisibility(View.GONE);
            quickKeysBar.setVisibility(View.GONE);
            return;
        }

        if (headerAction != null) headerAction.setTitle(active.getTitle());
        if (btnQuickRun != null) btnQuickRun.setVisibility(View.VISIBLE);
        welcomePane.setVisibility(View.GONE);
        editorPane.setVisibility(View.VISIBLE);
        quickKeysBar.setVisibility(View.VISIBLE);

        isUpdatingText = true;
        etCode.setText(active.getContent());
        etCode.setEnabled(!active.isReadOnly());
        isUpdatingText = false;

        undoStack.clear();
        redoStack.clear();
        lastSnapshot = active.getContent();
        updateGutter();
    }

    private void showFragmentPanel(String title, Fragment fragment) {
        if (headerAction != null) headerAction.setTitle(title);
        if (btnQuickRun != null) btnQuickRun.setVisibility(View.GONE);
        acodeTabStrip.setVisibility(View.GONE);
        acodeTabDivider.setVisibility(View.GONE);
        welcomePane.setVisibility(View.GONE);
        editorPane.setVisibility(View.GONE);
        quickKeysBar.setVisibility(View.GONE);
        fragmentHost.setVisibility(View.VISIBLE);

        getSupportFragmentManager()
                .beginTransaction()
                .replace(R.id.nav_host_fragment, fragment)
                .commit();
    }

    private void hideFragmentPanel() {
        if (fragmentHost != null) {
            fragmentHost.setVisibility(View.GONE);
        }
    }

    private void updateGutter() {
        if (tvGutter == null || etCode == null) return;
        String text = etCode.getText().toString();
        int lines = 1;
        for (int i = 0; i < text.length(); i++) {
            if (text.charAt(i) == '\n') lines++;
        }
        StringBuilder sb = new StringBuilder();
        for (int i = 1; i <= lines; i++) {
            sb.append(i).append('\n');
        }
        tvGutter.setText(sb.toString());
    }

    private void insertAtCursor(String text) {
        if (etCode == null || !etCode.isEnabled()) return;
        int start = Math.max(etCode.getSelectionStart(), 0);
        int end = Math.max(etCode.getSelectionEnd(), 0);
        etCode.getText().replace(Math.min(start, end), Math.max(start, end), text);
    }

    private void insertPair(String open, String close) {
        if (etCode == null || !etCode.isEnabled()) return;
        int start = Math.max(etCode.getSelectionStart(), 0);
        int end = Math.max(etCode.getSelectionEnd(), 0);
        int s = Math.min(start, end);
        etCode.getText().replace(s, Math.max(start, end), open + close);
        etCode.setSelection(Math.min(s + open.length(), etCode.length()));
    }

    private void moveCursor(int delta) {
        if (etCode == null) return;
        int pos = Math.max(0, Math.min(etCode.length(), etCode.getSelectionStart() + delta));
        etCode.setSelection(pos);
    }

    private void moveCursorLine(int lineDelta) {
        if (etCode == null) return;
        String text = etCode.getText().toString();
        int pos = Math.max(0, etCode.getSelectionStart());
        if (lineDelta < 0) {
            int prevNl = text.lastIndexOf('\n', Math.max(0, pos - 1));
            if (prevNl >= 0) etCode.setSelection(prevNl);
        } else {
            int nextNl = text.indexOf('\n', pos);
            if (nextNl >= 0 && nextNl + 1 <= text.length()) etCode.setSelection(nextNl + 1);
        }
    }

    private void performUndo() {
        if (undoStack.isEmpty()) return;
        redoStack.push(etCode.getText().toString());
        String prev = undoStack.pop();
        lastSnapshot = prev;
        isUpdatingText = true;
        etCode.setText(prev);
        etCode.setSelection(prev.length());
        isUpdatingText = false;
        EditorDocument doc = DocumentManager.getInstance().getActiveDocument();
        if (doc != null && !doc.isWelcome()) doc.setContent(prev);
        updateGutter();
    }

    private void performRedo() {
        if (redoStack.isEmpty()) return;
        undoStack.push(etCode.getText().toString());
        String next = redoStack.pop();
        lastSnapshot = next;
        isUpdatingText = true;
        etCode.setText(next);
        etCode.setSelection(next.length());
        isUpdatingText = false;
        EditorDocument doc = DocumentManager.getInstance().getActiveDocument();
        if (doc != null && !doc.isWelcome()) doc.setContent(next);
        updateGutter();
    }

    private void saveActiveDocumentWithPrompt() {
        DocumentManager dm = DocumentManager.getInstance();
        EditorDocument doc = dm.getActiveDocument();
        if (doc == null || doc.isWelcome()) return;

        if (doc.getFile() != null) {
            boolean ok = dm.saveActiveDocument();
            Toast.makeText(this, ok ? "Saved " + doc.getTitle() : "Failed to save file", Toast.LENGTH_SHORT).show();
            return;
        }

        EditText input = new EditText(this);
        input.setText(doc.getTitle());
        input.setSelection(input.getText().length());
        xime.ui.dialog.BlurPopup.show(new AlertDialog.Builder(this)
                .setTitle("Save File As")
                .setView(input)
                .setPositiveButton("Save", (d, w) -> {
                    String name = input.getText().toString().trim();
                    if (name.isEmpty()) name = "untitled.txt";
                    File dir = new File(Environment.getExternalStorageDirectory(), "HIDE");
                    if (!dir.exists()) dir.mkdirs();
                    File target = new File(dir, name);
                    boolean ok = dm.saveDocumentToFile(doc, target);
                    Toast.makeText(this, ok ? "Saved to HIDE/" + name : "Save failed", Toast.LENGTH_SHORT).show();
                })
                .setNegativeButton("Cancel", null)
                .create());
    }

    private void promptRenameActiveFile() {
        EditorDocument doc = DocumentManager.getInstance().getActiveDocument();
        if (doc == null || doc.isWelcome()) return;
        EditText input = new EditText(this);
        input.setText(doc.getTitle());
        xime.ui.dialog.BlurPopup.show(new AlertDialog.Builder(this)
                .setTitle("Rename")
                .setView(input)
                .setPositiveButton("Rename", (d, w) -> {
                    String newName = input.getText().toString().trim();
                    if (newName.isEmpty()) return;
                    if (doc.getFile() != null) {
                        File dst = new File(doc.getFile().getParentFile(), newName);
                        if (doc.getFile().renameTo(dst)) doc.setFile(dst);
                    } else {
                        doc.setTitle(newName);
                    }
                    bindActiveDocument();
                    if (tabAdapter != null) tabAdapter.notifyDataSetChanged();
                })
                .setNegativeButton("Cancel", null)
                .create());
    }

    private void showFileProperties() {
        EditorDocument doc = DocumentManager.getInstance().getActiveDocument();
        if (doc == null || doc.isWelcome()) return;
        String path = doc.getFile() != null ? doc.getFile().getAbsolutePath() : "Unsaved buffer";
        String info = "Name: " + doc.getTitle()
                + "\nPath: " + path
                + "\nLines: " + doc.getLineCount()
                + "\nCharacters: " + doc.getContent().length()
                + "\nEncoding: UTF-8";
        xime.ui.dialog.BlurPopup.show(new AlertDialog.Builder(this)
                .setTitle("File Properties")
                .setMessage(info)
                .setPositiveButton("OK", null)
                .create());
    }

    private void promptSearchInFile() {
        if (etCode == null) return;
        EditText input = new EditText(this);
        input.setHint("Search text…");
        xime.ui.dialog.BlurPopup.show(new AlertDialog.Builder(this)
                .setTitle("Search")
                .setView(input)
                .setPositiveButton("Find", (d, w) -> {
                    String q = input.getText().toString();
                    if (q.isEmpty()) return;
                    String content = etCode.getText().toString();
                    int from = Math.max(0, etCode.getSelectionEnd());
                    int idx = content.indexOf(q, from);
                    if (idx < 0) idx = content.indexOf(q);
                    if (idx >= 0) {
                        etCode.requestFocus();
                        etCode.setSelection(idx, idx + q.length());
                    } else {
                        Toast.makeText(this, "Not found", Toast.LENGTH_SHORT).show();
                    }
                })
                .setNegativeButton("Cancel", null)
                .create());
    }

    private void promptGoToLine() {
        if (etCode == null) return;
        EditText input = new EditText(this);
        input.setInputType(android.text.InputType.TYPE_CLASS_NUMBER);
        input.setHint("Line number");
        xime.ui.dialog.BlurPopup.show(new AlertDialog.Builder(this)
                .setTitle("Go to line")
                .setView(input)
                .setPositiveButton("Go", (d, w) -> {
                    try {
                        int target = Math.max(1, Integer.parseInt(input.getText().toString().trim()));
                        String text = etCode.getText().toString();
                        int line = 1, pos = 0;
                        while (line < target && pos < text.length()) {
                            if (text.charAt(pos) == '\n') line++;
                            pos++;
                        }
                        etCode.requestFocus();
                        etCode.setSelection(Math.min(pos, text.length()));
                    } catch (NumberFormatException ignored) {}
                })
                .setNegativeButton("Cancel", null)
                .create());
    }

    private void showCommandPalette() {
        String[] commands = {
                "New file (Ctrl+N)",
                "Open Explorer",
                "Save file",
                "Search in file",
                "Go to line",
                "Open Terminal",
                "Open Assistant AI",
                "Open Settings"
        };
        xime.ui.dialog.BlurPopup.show(new AlertDialog.Builder(this)
                .setTitle("Command Palette")
                .setItems(commands, (d, which) -> {
                    switch (which) {
                        case 0: createNewUntitledFile(); break;
                        case 1: selectFooterTab(R.id.nav_explorer); break;
                        case 2: saveActiveDocumentWithPrompt(); break;
                        case 3: promptSearchInFile(); break;
                        case 4: promptGoToLine(); break;
                        case 5: selectFooterTab(R.id.nav_terminal); break;
                        case 6: selectFooterTab(R.id.nav_assistant); break;
                        case 7: selectFooterTab(R.id.nav_settings); break;
                    }
                })
                .create());
    }

    private int dpToPx(int dp) {
        return Math.round(dp * getResources().getDisplayMetrics().density);
    }

    // --- Public hooks for HIDE fragments ---

    public HeaderMenu getHeaderAction() {
        return headerAction;
    }

    public void onFragmentAttached(String title, View scrollRoot, View linkedSearchView) {
        if (headerAction != null && title != null) {
            headerAction.setTitle(title);
            headerAction.updateScroll(0);
        }
        refreshGlassBlur();
    }

    public void navigateToTab(int itemId) {
        currentNavId = itemId;
        if (itemId == R.id.nav_home) {
            hideFragmentPanel();
            DocumentManager dm = DocumentManager.getInstance();
            for (int i = 0; i < dm.getOpenDocuments().size(); i++) {
                if (dm.getOpenDocuments().get(i).isWelcome()) {
                    dm.setActiveDocumentIndex(i);
                    return;
                }
            }
            bindActiveDocument();
        } else if (itemId == R.id.nav_explorer) {
            showFragmentPanel("Explorer", new ExplorerFragment());
        } else if (itemId == R.id.nav_editor) {
            hideFragmentPanel();
            DocumentManager dm = DocumentManager.getInstance();
            EditorDocument active = dm.getActiveDocument();
            if (active == null || active.isWelcome()) {
                boolean found = false;
                for (int i = 0; i < dm.getOpenDocuments().size(); i++) {
                    if (!dm.getOpenDocuments().get(i).isWelcome()) {
                        dm.setActiveDocumentIndex(i);
                        found = true;
                        break;
                    }
                }
                if (!found) dm.createNewDocument(null);
            } else {
                bindActiveDocument();
            }
        } else if (itemId == R.id.nav_assistant) {
            showFragmentPanel("Assistant AI", new AssistantFragment());
        } else if (itemId == R.id.nav_terminal) {
            showFragmentPanel("Terminal", new TerminalFragment());
        } else if (itemId == R.id.nav_settings) {
            showFragmentPanel("Settings", new SettingsFragment());
        }
    }

    @Override
    public void onDocumentsChanged() {
        if (tabAdapter != null) tabAdapter.notifyDataSetChanged();
    }

    @Override
    public void onActiveDocumentChanged(EditorDocument document) {
        hideFragmentPanel();
        if (bottomNav != null && document != null) {
            bottomNav.setSelectedItemId(document.isWelcome() ? R.id.nav_home : R.id.nav_editor);
        }
        bindActiveDocument();
    }
}
