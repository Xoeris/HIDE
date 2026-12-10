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
import com.xoeris.android.app.hide.adapter.RecentFilesAdapter;
import com.xoeris.android.app.hide.core.DocumentManager;
import com.xoeris.android.app.hide.core.WorkspaceManager;
import com.xoeris.android.app.hide.activity.HomeActivity;

import java.io.File;
import java.util.List;

public class HomeFragment extends Fragment {

    private RecyclerView rvRecentFiles;
    private RecentFilesAdapter recentAdapter;

    @Nullable
    @Override
    public View onCreateView(@NonNull LayoutInflater inflater, @Nullable ViewGroup container, @Nullable Bundle savedInstanceState) {
        return inflater.inflate(R.layout.fragment_home, container, false);
    }

    @Override
    public void onViewCreated(@NonNull View view, @Nullable Bundle savedInstanceState) {
        super.onViewCreated(view, savedInstanceState);

        View scrollRoot = view.findViewById(R.id.nested_scroll_home);
        if (getActivity() instanceof HomeActivity) {
            ((HomeActivity) getActivity()).onFragmentAttached("Workspace", scrollRoot, null);
        }

        WorkspaceManager workspaceManager = WorkspaceManager.getInstance(requireContext());

        // Storage / Workspace Info
        File activeDir = workspaceManager.getActiveDirectory();
        xime.ui.view.TextView tvPath = view.findViewById(R.id.tv_workspace_path);
        if (tvPath != null && activeDir != null) {
            tvPath.setText(activeDir.getAbsolutePath());
        }

        // Quick Actions
        view.findViewById(R.id.cardOpenFolder).setOnClickListener(v -> {
            if (getActivity() instanceof HomeActivity) {
                ((HomeActivity) getActivity()).navigateToTab(R.id.nav_explorer);
            }
        });

        view.findViewById(R.id.cardNewFile).setOnClickListener(v -> {
            boolean created = workspaceManager.createNewFile("new_script_" + System.currentTimeMillis() % 1000 + ".py");
            if (created) {
                Toast.makeText(requireContext(), "Created new file", Toast.LENGTH_SHORT).show();
                refreshRecentFiles();
            }
        });

        view.findViewById(R.id.cardAssistantPrompt).setOnClickListener(v -> {
            if (getActivity() instanceof HomeActivity) {
                ((HomeActivity) getActivity()).navigateToTab(R.id.nav_assistant);
            }
        });

        // Recent Files
        rvRecentFiles = view.findViewById(R.id.rvRecentFiles);
        rvRecentFiles.setLayoutManager(new LinearLayoutManager(requireContext()));
        refreshRecentFiles();
    }

    private void refreshRecentFiles() {
        if (rvRecentFiles == null) return;
        WorkspaceManager wm = WorkspaceManager.getInstance(requireContext());
        List<File> recents = wm.getRecentFiles();
        recentAdapter = new RecentFilesAdapter(recents, file -> {
            DocumentManager.getInstance().openFile(file);
            if (getActivity() instanceof HomeActivity) {
                ((HomeActivity) getActivity()).navigateToTab(R.id.nav_editor);
            }
        });
        rvRecentFiles.setAdapter(recentAdapter);
    }
}
