package com.xoeris.android.app.hide.fragment;

import android.os.Bundle;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.widget.EditText;

import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.fragment.app.Fragment;
import androidx.recyclerview.widget.LinearLayoutManager;
import androidx.recyclerview.widget.RecyclerView;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.adapter.AssistantChatAdapter;
import com.xoeris.android.app.hide.core.AssistantAIEngine;
import com.xoeris.android.app.hide.activity.HomeActivity;

public class AssistantFragment extends Fragment {

    private RecyclerView rvMessages;
    private AssistantChatAdapter chatAdapter;
    private View promptView;
    private View btnSend;

    @Nullable
    @Override
    public View onCreateView(@NonNull LayoutInflater inflater, @Nullable ViewGroup container, @Nullable Bundle savedInstanceState) {
        return inflater.inflate(R.layout.fragment_assistant, container, false);
    }

    @Override
    public void onViewCreated(@NonNull View view, @Nullable Bundle savedInstanceState) {
        super.onViewCreated(view, savedInstanceState);

        rvMessages = view.findViewById(R.id.rvAssistantMessages);
        promptView = view.findViewById(R.id.etAssistantPrompt);
        btnSend = view.findViewById(R.id.btnSendAssistantPrompt);

        rvMessages.setLayoutManager(new LinearLayoutManager(requireContext()));

        if (getActivity() instanceof HomeActivity) {
            ((HomeActivity) getActivity()).onFragmentAttached("Assistant AI", rvMessages, null);
        }

        AssistantAIEngine engine = AssistantAIEngine.getInstance();
        chatAdapter = new AssistantChatAdapter(engine.getConversation());
        rvMessages.setAdapter(chatAdapter);
        rvMessages.scrollToPosition(Math.max(0, engine.getConversation().size() - 1));

        btnSend.setOnClickListener(v -> {
            String prompt = "";
            if (promptView instanceof xime.ui.common.TextField) {
                prompt = ((xime.ui.common.TextField) promptView).getText().trim();
            } else if (promptView instanceof EditText) {
                prompt = ((EditText) promptView).getText().toString().trim();
            }
            if (!prompt.isEmpty()) {
                if (promptView instanceof xime.ui.common.TextField) {
                    ((xime.ui.common.TextField) promptView).setText("");
                } else if (promptView instanceof EditText) {
                    ((EditText) promptView).setText("");
                }
                chatAdapter.notifyItemInserted(engine.getConversation().size() - 1);
                rvMessages.scrollToPosition(engine.getConversation().size() - 1);

                engine.ask(prompt, new AssistantAIEngine.AssistantCallback() {
                    @Override
                    public void onResponse(String message) {
                        chatAdapter.notifyItemInserted(engine.getConversation().size() - 1);
                        rvMessages.scrollToPosition(engine.getConversation().size() - 1);
                    }

                    @Override
                    public void onError(String error) {
                        chatAdapter.notifyItemInserted(engine.getConversation().size() - 1);
                        rvMessages.scrollToPosition(engine.getConversation().size() - 1);
                    }
                });
            }
        });
    }
}
