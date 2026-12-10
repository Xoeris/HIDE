package com.xoeris.android.app.hide.model;

import java.io.File;

public class WorkspaceItem {
    private final File file;
    private final String name;
    private final boolean isDirectory;
    private final long length;
    private final long lastModified;

    public WorkspaceItem(File file) {
        this.file = file;
        this.name = file.getName();
        this.isDirectory = file.isDirectory();
        this.length = isDirectory ? 0 : file.length();
        this.lastModified = file.lastModified();
    }

    public File getFile() {
        return file;
    }

    public String getName() {
        return name;
    }

    public boolean isDirectory() {
        return isDirectory;
    }

    public long getLength() {
        return length;
    }

    public long getLastModified() {
        return lastModified;
    }

    public String getFormattedSize() {
        if (isDirectory) return "Folder";
        if (length < 1024) return length + " B";
        if (length < 1024 * 1024) return String.format("%.1f KB", length / 1024.0);
        return String.format("%.1f MB", length / (1024.0 * 1024.0));
    }
}
