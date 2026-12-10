package com.xoeris.android.app.hide.core;

import com.xoeris.android.app.hide.model.EditorDocument;

import java.io.BufferedReader;
import java.io.File;
import java.io.FileReader;
import java.io.FileWriter;
import java.io.IOException;
import java.util.ArrayList;
import java.util.List;

public class DocumentManager {
    private static DocumentManager instance;
    private final List<EditorDocument> openDocuments = new ArrayList<>();
    private int activeDocumentIndex = -1;
    private int untitledCounter = 0;

    public interface DocumentListener {
        void onDocumentsChanged();
        void onActiveDocumentChanged(EditorDocument document);
    }

    private final List<DocumentListener> listeners = new ArrayList<>();

    public static synchronized DocumentManager getInstance() {
        if (instance == null) {
            instance = new DocumentManager();
        }
        return instance;
    }

    private DocumentManager() {
        // Start on the Acode-style Welcome tab
        openDocuments.add(EditorDocument.createWelcome());
        activeDocumentIndex = 0;
    }

    public void addListener(DocumentListener listener) {
        if (listener != null && !listeners.contains(listener)) {
            listeners.add(listener);
        }
    }

    public void removeListener(DocumentListener listener) {
        listeners.remove(listener);
    }

    public List<EditorDocument> getOpenDocuments() {
        return openDocuments;
    }

    public EditorDocument getActiveDocument() {
        if (activeDocumentIndex >= 0 && activeDocumentIndex < openDocuments.size()) {
            return openDocuments.get(activeDocumentIndex);
        }
        return null;
    }

    public int getActiveDocumentIndex() {
        return activeDocumentIndex;
    }

    public void setActiveDocumentIndex(int index) {
        if (index >= 0 && index < openDocuments.size()) {
            this.activeDocumentIndex = index;
            notifyActiveDocumentChanged();
        }
    }

    public EditorDocument createNewDocument(String title) {
        EditorDocument doc = new EditorDocument(null, "");
        if (title != null && !title.trim().isEmpty()) {
            doc.setTitle(title.trim());
        } else {
            doc.setTitle(untitledCounter == 0 ? "untitled.txt" : ("untitled_" + untitledCounter + ".txt"));
            untitledCounter++;
        }
        openDocuments.add(doc);
        activeDocumentIndex = openDocuments.size() - 1;
        notifyDocumentsChanged();
        notifyActiveDocumentChanged();
        return doc;
    }

    public EditorDocument openFile(File file) {
        if (file == null || !file.exists()) return null;

        for (int i = 0; i < openDocuments.size(); i++) {
            EditorDocument doc = openDocuments.get(i);
            if (doc.getFile() != null && doc.getFile().getAbsolutePath().equals(file.getAbsolutePath())) {
                setActiveDocumentIndex(i);
                return doc;
            }
        }

        StringBuilder sb = new StringBuilder();
        try (BufferedReader reader = new BufferedReader(new FileReader(file))) {
            String line;
            while ((line = reader.readLine()) != null) {
                sb.append(line).append("\n");
            }
        } catch (IOException e) {
            sb.append("// Error reading file: ").append(e.getMessage());
        }

        EditorDocument newDoc = new EditorDocument(file, sb.toString());
        newDoc.setDirty(false);
        openDocuments.add(newDoc);
        activeDocumentIndex = openDocuments.size() - 1;
        notifyDocumentsChanged();
        notifyActiveDocumentChanged();
        return newDoc;
    }

    public boolean saveActiveDocument() {
        EditorDocument doc = getActiveDocument();
        if (doc == null || doc.isWelcome() || doc.getFile() == null) return false;
        return saveDocumentToFile(doc, doc.getFile());
    }

    public boolean saveDocumentToFile(EditorDocument doc, File target) {
        if (doc == null || target == null) return false;
        try (FileWriter writer = new FileWriter(target)) {
            writer.write(doc.getContent());
            doc.setFile(target);
            doc.markSaved();
            notifyDocumentsChanged();
            notifyActiveDocumentChanged();
            return true;
        } catch (IOException e) {
            return false;
        }
    }

    public boolean hasDirtyDocuments() {
        for (EditorDocument doc : openDocuments) {
            if (doc != null && doc.isDirty()) return true;
        }
        return false;
    }

    public List<EditorDocument> getDirtyDocuments() {
        List<EditorDocument> dirty = new ArrayList<>();
        for (EditorDocument doc : openDocuments) {
            if (doc != null && doc.isDirty()) {
                dirty.add(doc);
            }
        }
        return dirty;
    }

    public List<EditorDocument> getDirtyDocumentsForCloseOthers(int keepIndex) {
        List<EditorDocument> dirty = new ArrayList<>();
        if (keepIndex < 0 || keepIndex >= openDocuments.size()) return dirty;
        for (int i = 0; i < openDocuments.size(); i++) {
            if (i != keepIndex) {
                EditorDocument doc = openDocuments.get(i);
                if (doc != null && doc.isDirty()) dirty.add(doc);
            }
        }
        return dirty;
    }

    public List<EditorDocument> getDirtyDocumentsForCloseRight(int index) {
        List<EditorDocument> dirty = new ArrayList<>();
        if (index < 0 || index >= openDocuments.size() - 1) return dirty;
        for (int i = index + 1; i < openDocuments.size(); i++) {
            EditorDocument doc = openDocuments.get(i);
            if (doc != null && doc.isDirty()) dirty.add(doc);
        }
        return dirty;
    }

    public List<EditorDocument> getDirtyDocumentsForCloseLeft(int index) {
        List<EditorDocument> dirty = new ArrayList<>();
        if (index <= 0 || index >= openDocuments.size()) return dirty;
        for (int i = 0; i < index; i++) {
            EditorDocument doc = openDocuments.get(i);
            if (doc != null && doc.isDirty()) dirty.add(doc);
        }
        return dirty;
    }

    public static void confirmDiscardIfDirty(android.app.Activity activity, List<EditorDocument> dirtyDocs, Runnable onConfirm) {
        if (dirtyDocs == null || dirtyDocs.isEmpty()) {
            onConfirm.run();
            return;
        }
        if (activity == null || activity.isFinishing()) return;
        String message = dirtyDocs.size() == 1
                ? dirtyDocs.get(0).getTitle() + " has changes that are not saved."
                : dirtyDocs.size() + " files have changes that are not saved.";
        xime.ui.dialog.BlurPopup.show(new android.app.AlertDialog.Builder(activity)
                .setTitle("Discard changes?")
                .setMessage(message)
                .setNegativeButton("Keep editing", null)
                .setPositiveButton("Discard", (d, w) -> onConfirm.run())
                .create());
    }

    public static void confirmDiscardIfDirty(android.app.Activity activity, EditorDocument doc, Runnable onConfirm) {
        if (doc == null || !doc.isDirty()) {
            onConfirm.run();
            return;
        }
        List<EditorDocument> list = new ArrayList<>(1);
        list.add(doc);
        confirmDiscardIfDirty(activity, list, onConfirm);
    }

    public void closeDocument(int index) {
        if (index >= 0 && index < openDocuments.size()) {
            openDocuments.remove(index);
            if (openDocuments.isEmpty()) {
                openDocuments.add(EditorDocument.createWelcome());
                activeDocumentIndex = 0;
            } else {
                if (activeDocumentIndex >= openDocuments.size()) {
                    activeDocumentIndex = openDocuments.size() - 1;
                } else if (index < activeDocumentIndex) {
                    activeDocumentIndex--;
                }
            }
            notifyDocumentsChanged();
            notifyActiveDocumentChanged();
        }
    }

    public void closeOthers(int keepIndex) {
        if (keepIndex < 0 || keepIndex >= openDocuments.size()) return;
        EditorDocument keep = openDocuments.get(keepIndex);
        openDocuments.clear();
        openDocuments.add(keep);
        activeDocumentIndex = 0;
        notifyDocumentsChanged();
        notifyActiveDocumentChanged();
    }

    public void closeRight(int index) {
        if (index < 0 || index >= openDocuments.size() - 1) return;
        while (openDocuments.size() - 1 > index) {
            openDocuments.remove(openDocuments.size() - 1);
        }
        if (activeDocumentIndex >= openDocuments.size()) {
            activeDocumentIndex = openDocuments.size() - 1;
        }
        notifyDocumentsChanged();
        notifyActiveDocumentChanged();
    }

    public void closeLeft(int index) {
        if (index <= 0 || index >= openDocuments.size()) return;
        for (int i = 0; i < index; i++) {
            openDocuments.remove(0);
        }
        activeDocumentIndex = Math.max(0, activeDocumentIndex - index);
        notifyDocumentsChanged();
        notifyActiveDocumentChanged();
    }

    private void notifyDocumentsChanged() {
        for (DocumentListener l : new ArrayList<>(listeners)) {
            l.onDocumentsChanged();
        }
    }

    private void notifyActiveDocumentChanged() {
        EditorDocument active = getActiveDocument();
        for (DocumentListener l : new ArrayList<>(listeners)) {
            l.onActiveDocumentChanged(active);
        }
    }
}
