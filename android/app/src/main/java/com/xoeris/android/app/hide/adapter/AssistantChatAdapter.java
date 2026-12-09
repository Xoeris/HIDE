package com.xoeris.android.app.hide.adapter;

import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.widget.ImageView;
import android.widget.TextView;

import androidx.annotation.NonNull;
import androidx.core.content.ContextCompat;
import androidx.recyclerview.widget.RecyclerView;

import com.google.android.material.card.MaterialCardView;
import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.model.ChatMessage;

import java.util.List;

public class AssistantChatAdapter extends RecyclerView.Adapter<AssistantChatAdapter.ViewHolder> {

    private final List<ChatMessage> messages;

    public AssistantChatAdapter(List<ChatMessage> messages) {
        this.messages = messages;
    }

    @NonNull
    @Override
    public ViewHolder onCreateViewHolder(@NonNull ViewGroup parent, int viewType) {
        View view = LayoutInflater.from(parent.getContext()).inflate(R.layout.item_assistant_message, parent, false);
        return new ViewHolder(view);
    }

    @Override
    public void onBindViewHolder(@NonNull ViewHolder holder, int position) {
        ChatMessage msg = messages.get(position);
        holder.tvBody.setText(msg.getText());
        holder.tvTime.setText(msg.getTimestamp());

        if (msg.isUser()) {
            holder.ivAvatar.setImageResource(R.drawable.ic_person);
            holder.tvSender.setText("You");
            holder.tvSender.setTextColor(ContextCompat.getColor(holder.itemView.getContext(), R.color.white));
            holder.cardBubble.setCardBackgroundColor(ContextCompat.getColor(holder.itemView.getContext(), R.color.md_theme_dark_surfaceVariant));
        } else {
            holder.ivAvatar.setImageResource(R.drawable.ic_assistant);
            holder.tvSender.setText("Assistant Agent");
            holder.tvSender.setTextColor(ContextCompat.getColor(holder.itemView.getContext(), R.color.yellow_primary));
            holder.cardBubble.setCardBackgroundColor(ContextCompat.getColor(holder.itemView.getContext(), R.color.md_theme_dark_surface));
        }
    }

    @Override
    public int getItemCount() {
        return messages.size();
    }

    static class ViewHolder extends RecyclerView.ViewHolder {
        ImageView ivAvatar;
        TextView tvSender, tvBody, tvTime;
        MaterialCardView cardBubble;

        ViewHolder(View itemView) {
            super(itemView);
            ivAvatar = itemView.findViewById(R.id.ivSenderAvatar);
            tvSender = itemView.findViewById(R.id.tvSenderName);
            tvBody = itemView.findViewById(R.id.tvMessageBody);
            tvTime = itemView.findViewById(R.id.tvMessageTimestamp);
            cardBubble = itemView.findViewById(R.id.cardMessageBubble);
        }
    }
}
