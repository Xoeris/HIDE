package com.xoeris.android.app.hide.adapter;

import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.widget.ImageView;
import xime.ui.view.TextView;

import androidx.annotation.NonNull;
import androidx.core.content.ContextCompat;
import androidx.recyclerview.widget.RecyclerView;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.model.WorkspaceItem;

import java.text.SimpleDateFormat;
import java.util.Date;
import java.util.List;
import java.util.Locale;

public class ExplorerAdapter extends RecyclerView.Adapter<ExplorerAdapter.ViewHolder> {

    public interface OnItemClickListener {
        void onItemClick(WorkspaceItem item);
    }

    private final List<WorkspaceItem> items;
    private final OnItemClickListener listener;

    public ExplorerAdapter(List<WorkspaceItem> items, OnItemClickListener listener) {
        this.items = items;
        this.listener = listener;
    }

    @NonNull
    @Override
    public ViewHolder onCreateViewHolder(@NonNull ViewGroup parent, int viewType) {
        View view = LayoutInflater.from(parent.getContext()).inflate(R.layout.item_explorer_file, parent, false);
        return new ViewHolder(view);
    }

    @Override
    public void onBindViewHolder(@NonNull ViewHolder holder, int position) {
        WorkspaceItem item = items.get(position);
        holder.tvName.setText(item.getName());
        holder.tvSize.setText(item.getFormattedSize());

        String dateStr = new SimpleDateFormat("MMM dd, yyyy", Locale.getDefault()).format(new Date(item.getLastModified()));
        holder.tvSub.setText(dateStr);

        if (item.isDirectory()) {
            holder.ivIcon.setImageResource(R.drawable.ic_files);
            holder.ivIcon.setColorFilter(ContextCompat.getColor(holder.itemView.getContext(), R.color.yellow_primary));
        } else {
            holder.ivIcon.setImageResource(R.drawable.ic_code);
            holder.ivIcon.setColorFilter(ContextCompat.getColor(holder.itemView.getContext(), R.color.white));
        }

        holder.itemView.setOnClickListener(v -> {
            if (listener != null) listener.onItemClick(item);
        });
    }

    @Override
    public int getItemCount() {
        return items.size();
    }

    static class ViewHolder extends RecyclerView.ViewHolder {
        ImageView ivIcon;
        TextView tvName, tvSub, tvSize;

        ViewHolder(View itemView) {
            super(itemView);
            ivIcon = itemView.findViewById(R.id.ivExplorerItemIcon);
            tvName = itemView.findViewById(R.id.tvExplorerItemName);
            tvSub = itemView.findViewById(R.id.tvExplorerItemSub);
            tvSize = itemView.findViewById(R.id.tvExplorerItemSize);
        }
    }
}
