package com.xoeris.android.app.hide.fragment;

import android.os.Bundle;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.widget.Toast;

import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.fragment.app.Fragment;
import androidx.recyclerview.widget.LinearLayoutManager;
import androidx.recyclerview.widget.RecyclerView;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.adapter.ExplorerAdapter;
import com.xoeris.android.app.hide.core.DocumentManager;
import com.xoeris.android.app.hide.core.WorkspaceManager;
import com.xoeris.android.app.hide.model.WorkspaceItem;
import com.xoeris.android.app.hide.activity.HomeActivity;

import java.io.File;
import java.util.List;

public class ExplorerFragment extends Fragment {

    private RecyclerView rvFileList;
    private ExplorerAdapter explorerAdapter;
    private android.widget.TextView tvCurrentPath;
    private View tvEmptyDirectory;

    @Nullable
    @Override
    public View onCreateView(@NonNull LayoutInflater inflater, @Nullable ViewGroup container, @Nullable Bundle savedInstanceState) {
        return inflater.inflate(R.layout.fragment_explorer, container, false);
    }

    @Override
    public void onViewCreated(@NonNull View view, @Nullable Bundle savedInstanceState) {
        super.onViewCreated(view, savedInstanceState);

        rvFileList = view.findViewById(R.id.rvFileList);
        tvCurrentPath = view.findViewById(R.id.tvCurrentPath);
        tvEmptyDirectory = view.findViewById(R.id.tvEmptyDirectory);

        rvFileList.setLayoutManager(new LinearLayoutManager(requireContext()));

        if (getActivity() instanceof HomeActivity) {
            ((HomeActivity) getActivity()).onFragmentAttached("Explorer", rvFileList, null);
        }

        view.findViewById(R.id.btnExplorerUp).setOnClickListener(v -> navigateUp());
        view.findViewById(R.id.btnExplorerRefresh).setOnClickListener(v -> refreshList());
        view.findViewById(R.id.btnExplorerNewFile).setOnClickListener(v -> createQuickFile());

        refreshList();
    }

    private void refreshList() {
        WorkspaceManager wm = WorkspaceManager.getInstance(requireContext());
        File currentDir = wm.getActiveDirectory();
        if (tvCurrentPath != null && currentDir != null) {
            tvCurrentPath.setText(currentDir.getAbsolutePath());
        }

        List<WorkspaceItem> items = wm.listCurrentFiles();
        if (tvEmptyDirectory != null) {
            tvEmptyDirectory.setVisibility(items.isEmpty() ? View.VISIBLE : View.GONE);
        }

        explorerAdapter = new ExplorerAdapter(items, item -> {
            if (item.isDirectory()) {
                wm.setActiveDirectory(item.getFile());
                refreshList();
            } else {
                wm.addRecentFile(item.getFile());
                DocumentManager.getInstance().openFile(item.getFile());
                if (getActivity() instanceof HomeActivity) {
                    ((HomeActivity) getActivity()).navigateToTab(R.id.nav_editor);
                }
            }
        });
        rvFileList.setAdapter(explorerAdapter);
    }

    private void navigateUp() {
        WorkspaceManager wm = WorkspaceManager.getInstance(requireContext());
        File current = wm.getActiveDirectory();
        if (current != null && current.getParentFile() != null) {
            wm.setActiveDirectory(current.getParentFile());
            refreshList();
        }
    }

    private void createQuickFile() {
        WorkspaceManager wm = WorkspaceManager.getInstance(requireContext());
        String name = "file_" + System.currentTimeMillis() % 1000 + ".txt";
        if (wm.createNewFile(name)) {
            Toast.makeText(requireContext(), "Created " + name, Toast.LENGTH_SHORT).show();
            refreshList();
        }
    }
}
