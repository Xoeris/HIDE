package com.xoeris.android.app.hide.core;

import android.content.Context;
import android.os.Environment;

import com.xoeris.android.app.hide.model.WorkspaceItem;

import java.io.File;
import java.io.IOException;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

public class WorkspaceManager {
    private static WorkspaceManager instance;
    private File activeDirectory;
    private final List<File> recentFiles = new ArrayList<>();

    private WorkspaceManager(Context context) {
        File defaultDir = new File(Environment.getExternalStorageDirectory(), "HIDEProjects");
        if (!defaultDir.exists()) {
            defaultDir.mkdirs();
        }
        if (!defaultDir.canRead()) {
            defaultDir = context.getExternalFilesDir(null);
            if (defaultDir == null) {
                defaultDir = context.getFilesDir();
            }
        }
        this.activeDirectory = defaultDir;
        initSampleWorkspace();
    }

    public static synchronized WorkspaceManager getInstance(Context context) {
        if (instance == null) {
            instance = new WorkspaceManager(context.getApplicationContext());
        }
        return instance;
    }

    private void initSampleWorkspace() {
        if (activeDirectory != null && activeDirectory.exists()) {
            File helloFile = new File(activeDirectory, "main.cpp");
            if (!helloFile.exists()) {
                try {
                    helloFile.createNewFile();
                    java.io.FileWriter writer = new java.io.FileWriter(helloFile);
                    writer.write("#include <iostream>\n\nint main() {\n    std::cout << \"Hello from HIDE on Android!\" << std::endl;\n    return 0;\n}\n");
                    writer.close();
                } catch (IOException ignored) {}
            }
            recentFiles.add(helloFile);
        }
    }

    public File getActiveDirectory() {
        return activeDirectory;
    }

    public void setActiveDirectory(File directory) {
        if (directory != null && directory.isDirectory()) {
            this.activeDirectory = directory;
        }
    }

    public List<WorkspaceItem> listCurrentFiles() {
        List<WorkspaceItem> items = new ArrayList<>();
        if (activeDirectory != null && activeDirectory.exists()) {
            File[] files = activeDirectory.listFiles();
            if (files != null) {
                for (File f : files) {
                    items.add(new WorkspaceItem(f));
                }
                Collections.sort(items, (a, b) -> {
                    if (a.isDirectory() && !b.isDirectory()) return -1;
                    if (!a.isDirectory() && b.isDirectory()) return 1;
                    return a.getName().compareToIgnoreCase(b.getName());
                });
            }
        }
        return items;
    }

    public boolean createNewFile(String fileName) {
        if (activeDirectory == null || fileName == null || fileName.trim().isEmpty()) return false;
        File file = new File(activeDirectory, fileName.trim());
        try {
            boolean created = file.createNewFile();
            if (created) {
                addRecentFile(file);
            }
            return created;
        } catch (IOException e) {
            return false;
        }
    }

    public boolean createNewFolder(String folderName) {
        if (activeDirectory == null || folderName == null || folderName.trim().isEmpty()) return false;
        File dir = new File(activeDirectory, folderName.trim());
        return dir.mkdirs();
    }

    public void addRecentFile(File file) {
        if (file == null) return;
        recentFiles.remove(file);
        recentFiles.add(0, file);
        if (recentFiles.size() > 10) {
            recentFiles.remove(recentFiles.size() - 1);
        }
    }

    public List<File> getRecentFiles() {
        return new ArrayList<>(recentFiles);
    }
}
