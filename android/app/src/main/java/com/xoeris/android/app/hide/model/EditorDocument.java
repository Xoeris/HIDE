package com.xoeris.android.app.hide.model;

import java.io.File;
import java.util.Objects;

public class EditorDocument {
    private File file;
    private String title;
    private String content;
    private String savedContent;
    private boolean isDirty;
    private boolean welcome;
    private boolean readOnly;

    public EditorDocument(File file, String content) {
        this(file, content, false);
    }

    public EditorDocument(File file, String content, boolean welcome) {
        this.file = file;
        this.welcome = welcome;
        this.title = welcome ? "Welcome" : (file != null ? file.getName() : "untitled.txt");
        this.content = content != null ? content : "";
        this.savedContent = welcome ? this.content : (file != null ? this.content : "");
        this.isDirty = !welcome && !Objects.equals(this.content, this.savedContent);
        this.readOnly = false;
    }

    public static EditorDocument createWelcome() {
        return new EditorDocument(null, "", true);
    }

    public boolean isWelcome() {
        return welcome;
    }

    public boolean isReadOnly() {
        return readOnly;
    }

    public void setReadOnly(boolean readOnly) {
        this.readOnly = readOnly;
    }

    public File getFile() {
        return file;
    }

    public void setFile(File file) {
        this.file = file;
        if (file != null) {
            this.title = file.getName();
            this.welcome = false;
        }
    }

    public String getTitle() {
        return title;
    }

    public void setTitle(String title) {
        this.title = title;
    }

    public String getSubtitle() {
        if (welcome) return "Get Started";
        if (file == null) return "New file";
        String path = file.getParent();
        if (path == null) return file.getName();
        return path.replace("/storage/emulated/0/", "");
    }

    public String getContent() {
        return content;
    }

    public String getSavedContent() {
        return savedContent;
    }

    public void setContent(String content) {
        this.content = content != null ? content : "";
        if (welcome) {
            this.isDirty = false;
        } else {
            this.isDirty = !Objects.equals(this.content, this.savedContent);
        }
    }

    public void markSaved() {
        this.savedContent = this.content != null ? this.content : "";
        this.isDirty = false;
    }

    public boolean isDirty() {
        return !welcome && isDirty;
    }

    public void setDirty(boolean dirty) {
        this.isDirty = !welcome && dirty;
        if (!this.isDirty) {
            this.savedContent = this.content != null ? this.content : "";
        }
    }

    public int getLineCount() {
        if (content == null || content.isEmpty()) return 1;
        int count = 1;
        for (int i = 0; i < content.length(); i++) {
            if (content.charAt(i) == '\n') count++;
        }
        return count;
    }
}
