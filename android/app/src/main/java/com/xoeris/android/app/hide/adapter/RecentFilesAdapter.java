package com.xoeris.android.app.hide.adapter;

import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import xime.ui.view.TextView;

import androidx.annotation.NonNull;
import androidx.recyclerview.widget.RecyclerView;

import com.xoeris.android.app.hide.R;

import java.io.File;
import java.util.List;

public class RecentFilesAdapter extends RecyclerView.Adapter<RecentFilesAdapter.ViewHolder> {

    public interface OnFileClickListener {
        void onFileClick(File file);
    }

    private final List<File> files;
    private final OnFileClickListener listener;

    public RecentFilesAdapter(List<File> files, OnFileClickListener listener) {
        this.files = files;
        this.listener = listener;
    }

    @NonNull
    @Override
    public ViewHolder onCreateViewHolder(@NonNull ViewGroup parent, int viewType) {
        View view = LayoutInflater.from(parent.getContext()).inflate(R.layout.item_workspace_recent, parent, false);
        return new ViewHolder(view);
    }

    @Override
    public void onBindViewHolder(@NonNull ViewHolder holder, int position) {
        File file = files.get(position);
        holder.tvName.setText(file.getName());
        holder.tvPath.setText(file.getAbsolutePath());
        holder.itemView.setOnClickListener(v -> {
            if (listener != null) listener.onFileClick(file);
        });
    }

    @Override
    public int getItemCount() {
        return files.size();
    }

    static class ViewHolder extends RecyclerView.ViewHolder {
        TextView tvName, tvPath, tvTime;

        ViewHolder(View itemView) {
            super(itemView);
            tvName = itemView.findViewById(R.id.tvRecentFileName);
            tvPath = itemView.findViewById(R.id.tvRecentFilePath);
            tvTime = itemView.findViewById(R.id.tvRecentFileTime);
        }
    }
}
