package com.xoeris.android.app.hide.fragment;

import android.os.Bundle;
import android.text.Editable;
import android.text.TextWatcher;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.widget.EditText;
import xime.ui.view.TextView;
import android.widget.Toast;

import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.fragment.app.Fragment;
import androidx.recyclerview.widget.LinearLayoutManager;
import androidx.recyclerview.widget.RecyclerView;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.adapter.EditorTabAdapter;
import com.xoeris.android.app.hide.core.DocumentManager;
import com.xoeris.android.app.hide.model.EditorDocument;
import com.xoeris.android.app.hide.activity.HomeActivity;

public class EditorFragment extends Fragment implements DocumentManager.DocumentListener {

    private RecyclerView rvTabs;
    private EditorTabAdapter tabAdapter;
    private EditText etCode;
    private TextView tvGutter;
    private TextView tvStatusPosition;
    private TextView tvStatusMeta;
    private boolean isUpdatingText = false;

    @Nullable
    @Override
    public View onCreateView(@NonNull LayoutInflater inflater, @Nullable ViewGroup container, @Nullable Bundle savedInstanceState) {
        return inflater.inflate(R.layout.fragment_editor, container, false);
    }

    @Override
    public void onViewCreated(@NonNull View view, @Nullable Bundle savedInstanceState) {
        super.onViewCreated(view, savedInstanceState);

        rvTabs = view.findViewById(R.id.rvEditorTabs);
        etCode = view.findViewById(R.id.etCodeContent);
        tvGutter = view.findViewById(R.id.tvGutter);
        tvStatusPosition = view.findViewById(R.id.tvEditorStatusPosition);
        tvStatusMeta = view.findViewById(R.id.tvEditorStatusMeta);

        rvTabs.setLayoutManager(new LinearLayoutManager(requireContext(), LinearLayoutManager.HORIZONTAL, false));

        if (getActivity() instanceof HomeActivity) {
            ((HomeActivity) getActivity()).onFragmentAttached("Editor", view.findViewById(R.id.editorVerticalScroll), null);
        }

        DocumentManager dm = DocumentManager.getInstance();
        dm.addListener(this);

        initTabAdapter();
        bindActiveDocument();
        setupSymbolBar(view);

        view.findViewById(R.id.btnSaveDoc).setOnClickListener(v -> {
            boolean saved = dm.saveActiveDocument();
            Toast.makeText(requireContext(), saved ? "Document saved" : "No target file to save", Toast.LENGTH_SHORT).show();
        });

        view.findViewById(R.id.btnRunDoc).setOnClickListener(v -> {
            EditorDocument doc = dm.getActiveDocument();
            String name = (doc != null && doc.getTitle() != null) ? doc.getTitle() : "code";
            Toast.makeText(requireContext(), "Running " + name + " in HIDE runtime…", Toast.LENGTH_SHORT).show();
        });

        etCode.addTextChangedListener(new TextWatcher() {
            @Override
            public void beforeTextChanged(CharSequence s, int start, int count, int after) {}

            @Override
            public void onTextChanged(CharSequence s, int start, int before, int count) {
                if (!isUpdatingText) {
                    EditorDocument doc = dm.getActiveDocument();
                    if (doc != null) {
                        doc.setContent(s.toString());
                    }
                    updateGutter();
                }
            }

            @Override
            public void afterTextChanged(Editable s) {}
        });
    }

    private void initTabAdapter() {
        DocumentManager dm = DocumentManager.getInstance();
        tabAdapter = new EditorTabAdapter(dm.getOpenDocuments(), dm.getActiveDocumentIndex(), new EditorTabAdapter.OnTabClickListener() {
            @Override
            public void onTabSelect(int index) {
                dm.setActiveDocumentIndex(index);
            }

            @Override
            public void onTabClose(int index) {
                EditorDocument doc = (index >= 0 && index < dm.getOpenDocuments().size())
                        ? dm.getOpenDocuments().get(index) : null;
                DocumentManager.confirmDiscardIfDirty(getActivity(), doc, () -> dm.closeDocument(index));
            }
        });
        rvTabs.setAdapter(tabAdapter);
    }

    private void bindActiveDocument() {
        DocumentManager dm = DocumentManager.getInstance();
        EditorDocument active = dm.getActiveDocument();
        if (active != null) {
            isUpdatingText = true;
            etCode.setText(active.getContent());
            isUpdatingText = false;
            updateGutter();
            if (tvStatusMeta != null) {
                tvStatusMeta.setText("UTF-8 · " + active.getTitle());
            }
        }
        if (tabAdapter != null) {
            tabAdapter.setSelectedIndex(dm.getActiveDocumentIndex());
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
            sb.append(i).append("\n");
        }
        tvGutter.setText(sb.toString());
        if (tvStatusPosition != null) {
            tvStatusPosition.setText(String.format("Lines: %d", lines));
        }
    }

    private void setupSymbolBar(View root) {
        int[] symbolIds = {
                R.id.symTab, R.id.symBraceOpen, R.id.symBraceClose,
                R.id.symParenOpen, R.id.symParenClose, R.id.symBracketOpen,
                R.id.symBracketClose, R.id.symSemicolon, R.id.symEqual,
                R.id.symQuote, R.id.symSlash, R.id.symColon, R.id.symArrow
        };

        String[] symbols = {
                "    ", "{", "}", "(", ")", "[", "]", ";", "=", "\"", "/", ":", "->"
        };

        for (int i = 0; i < symbolIds.length; i++) {
            View symView = root.findViewById(symbolIds[i]);
            if (symView != null) {
                final String s = symbols[i];
                symView.setOnClickListener(v -> insertSymbol(s));
            }
        }
    }

    private void insertSymbol(String symbol) {
        int start = Math.max(etCode.getSelectionStart(), 0);
        int end = Math.max(etCode.getSelectionEnd(), 0);
        etCode.getText().replace(Math.min(start, end), Math.max(start, end), symbol, 0, symbol.length());
    }

    @Override
    public void onDocumentsChanged() {
        if (tabAdapter != null) tabAdapter.notifyDataSetChanged();
    }

    @Override
    public void onActiveDocumentChanged(EditorDocument document) {
        bindActiveDocument();
    }

    @Override
    public void onDestroyView() {
        super.onDestroyView();
        DocumentManager.getInstance().removeListener(this);
    }
}
