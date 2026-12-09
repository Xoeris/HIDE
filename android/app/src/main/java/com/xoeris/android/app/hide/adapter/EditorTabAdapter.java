package com.xoeris.android.app.hide.adapter;

import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import xime.ui.view.TextView;

import androidx.annotation.NonNull;
import androidx.core.content.ContextCompat;
import androidx.recyclerview.widget.RecyclerView;

import com.google.android.material.card.MaterialCardView;
import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.model.EditorDocument;

import java.util.List;

public class EditorTabAdapter extends RecyclerView.Adapter<EditorTabAdapter.ViewHolder> {

    public interface OnTabClickListener {
        void onTabSelect(int index);
        void onTabClose(int index);
    }

    private final List<EditorDocument> documents;
    private int selectedIndex;
    private final OnTabClickListener listener;

    public EditorTabAdapter(List<EditorDocument> documents, int selectedIndex, OnTabClickListener listener) {
        this.documents = documents;
        this.selectedIndex = selectedIndex;
        this.listener = listener;
    }

    public void setSelectedIndex(int index) {
        this.selectedIndex = index;
        notifyDataSetChanged();
    }

    @NonNull
    @Override
    public ViewHolder onCreateViewHolder(@NonNull ViewGroup parent, int viewType) {
        View view = LayoutInflater.from(parent.getContext()).inflate(R.layout.item_editor_tab, parent, false);
        return new ViewHolder(view);
    }

    @Override
    public void onBindViewHolder(@NonNull ViewHolder holder, int position) {
        EditorDocument doc = documents.get(position);
        String title = doc.getTitle() + (doc.isDirty() ? " •" : "");
        holder.tvTitle.setText(title);

        boolean isSelected = (position == selectedIndex);
        holder.activeIndicator.setVisibility(isSelected ? View.VISIBLE : View.GONE);
        holder.card.setCardBackgroundColor(ContextCompat.getColor(holder.itemView.getContext(),
                isSelected ? R.color.md_theme_dark_surface : R.color.md_theme_dark_surfaceVariant));

        holder.itemView.setOnClickListener(v -> {
            if (listener != null) listener.onTabSelect(holder.getBindingAdapterPosition());
        });

        holder.btnClose.setOnClickListener(v -> {
            if (listener != null) listener.onTabClose(holder.getBindingAdapterPosition());
        });
    }

    @Override
    public int getItemCount() {
        return documents.size();
    }

    static class ViewHolder extends RecyclerView.ViewHolder {
        MaterialCardView card;
        TextView tvTitle;
        View btnClose, activeIndicator;

        ViewHolder(View itemView) {
            super(itemView);
            card = itemView.findViewById(R.id.cardEditorTab);
            tvTitle = itemView.findViewById(R.id.tvTabTitle);
            btnClose = itemView.findViewById(R.id.btnTabClose);
            activeIndicator = itemView.findViewById(R.id.tabActiveIndicator);
        }
    }
}
