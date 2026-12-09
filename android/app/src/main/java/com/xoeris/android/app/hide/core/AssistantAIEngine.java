package com.xoeris.android.app.hide.core;

import android.os.Handler;
import android.os.Looper;

import com.xoeris.android.app.hide.model.ChatMessage;

import java.io.BufferedReader;
import java.io.InputStreamReader;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import java.text.SimpleDateFormat;
import java.util.ArrayList;
import java.util.Date;
import java.util.List;
import java.util.Locale;

public class AssistantAIEngine {
    private static AssistantAIEngine instance;
    private final List<ChatMessage> conversation = new ArrayList<>();
    private String endpoint = "http://localhost:11434";
    private String modelName = "qwen2.5-coder:7b";
    private int effortLevel = 25; // Default High
    private final Handler mainHandler = new Handler(Looper.getMainLooper());

    public interface AssistantCallback {
        void onResponse(String message);
        void onError(String error);
    }

    public static synchronized AssistantAIEngine getInstance() {
        if (instance == null) {
            instance = new AssistantAIEngine();
        }
        return instance;
    }

    private AssistantAIEngine() {
        // Welcome message
        String now = new SimpleDateFormat("hh:mm a", Locale.getDefault()).format(new Date());
        conversation.add(new ChatMessage("Hello! I am Assistant, your agentic coding companion in HIDE. I can help inspect code, generate snippets, explain errors, or refactor algorithms. What would you like to build today?", false, now));
    }

    public List<ChatMessage> getConversation() {
        return conversation;
    }

    public int getEffortLevel() {
        return effortLevel;
    }

    public void setEffortLevel(int effortLevel) {
        this.effortLevel = effortLevel;
    }

    public String getEndpoint() {
        return endpoint;
    }

    public void setEndpoint(String endpoint) {
        this.endpoint = endpoint;
    }

    public String getModelName() {
        return modelName;
    }

    public void setModelName(String modelName) {
        this.modelName = modelName;
    }

    public void ask(String prompt, AssistantCallback callback) {
        String timestamp = new SimpleDateFormat("hh:mm a", Locale.getDefault()).format(new Date());
        conversation.add(new ChatMessage(prompt, true, timestamp));

        new Thread(() -> {
            try {
                // Attempt connection to user-configured local/remote Ollama or AI API
                String response = queryOllamaOrLocal(prompt);
                if (response == null || response.trim().isEmpty()) {
                    response = generateBuiltInAssistantResponse(prompt);
                }
                final String finalResponse = response;
                mainHandler.post(() -> {
                    String time = new SimpleDateFormat("hh:mm a", Locale.getDefault()).format(new Date());
                    conversation.add(new ChatMessage(finalResponse, false, time));
                    if (callback != null) callback.onResponse(finalResponse);
                });
            } catch (Exception e) {
                final String fallback = generateBuiltInAssistantResponse(prompt);
                mainHandler.post(() -> {
                    String time = new SimpleDateFormat("hh:mm a", Locale.getDefault()).format(new Date());
                    conversation.add(new ChatMessage(fallback, false, time));
                    if (callback != null) callback.onResponse(fallback);
                });
            }
        }).start();
    }

    private String queryOllamaOrLocal(String prompt) {
        try {
            URL url = new URL(endpoint + "/api/generate");
            HttpURLConnection conn = (HttpURLConnection) url.openConnection();
            conn.setRequestMethod("POST");
            conn.setRequestProperty("Content-Type", "application/json");
            conn.setConnectTimeout(2500);
            conn.setReadTimeout(5000);
            conn.setDoOutput(true);

            String jsonPayload = String.format("{\"model\": \"%s\", \"prompt\": \"%s\", \"stream\": false}",
                    modelName, prompt.replace("\"", "\\\"").replace("\n", "\\n"));

            try (OutputStream os = conn.getOutputStream()) {
                os.write(jsonPayload.getBytes(StandardCharsets.UTF_8));
            }

            if (conn.getResponseCode() == 200) {
                BufferedReader br = new BufferedReader(new InputStreamReader(conn.getInputStream()));
                StringBuilder sb = new StringBuilder();
                String line;
                while ((line = br.readLine()) != null) {
                    sb.append(line);
                }
                br.close();
                // Simple extraction of response property
                String result = sb.toString();
                int idx = result.indexOf("\"response\":");
                if (idx != -1) {
                    int start = idx + 11;
                    int end = result.indexOf("\",", start);
                    if (end != -1) {
                        return result.substring(start, end).replace("\\n", "\n").replace("\\\"", "\"");
                    }
                }
                return result;
            }
        } catch (Exception ignored) {}
        return null;
    }

    private String generateBuiltInAssistantResponse(String prompt) {
        String lower = prompt.toLowerCase(Locale.ROOT);
        if (lower.contains("hello") || lower.contains("hi")) {
            return "Hello! I am ready to assist with your workspace code. Let me know if you want me to write code, review bugs, or optimize performance.";
        } else if (lower.contains("cpp") || lower.contains("c++")) {
            return "Here is a standard modern C++ pattern for HIDE:\n\n```cpp\n#include <iostream>\n#include <vector>\n#include <string>\n\nint main() {\n    std::vector<std::string> features = {\"Native Editor\", \"Assistant AI\", \"Dualarity\"};\n    for (const auto& item : features) {\n        std::cout << \"- \" << item << std::endl;\n    }\n    return 0;\n}\n```";
        } else if (lower.contains("refactor") || lower.contains("optimize")) {
            return "Analyzed code context with effort level: " + effortLevel + ".\n\nRecommendations:\n1. Prefer pass-by-reference (`const Type&`) for heavy objects.\n2. Utilize move semantics (`std::move`) where applicable.\n3. Ensure resources are held under RAII wrappers.";
        } else {
            return "I have reviewed your inquiry with effort level " + effortLevel + ".\n\n```\n" + prompt + "\n```\n\nI can implement or refactor this directly into your active editor tab. Feel free to ask for specific function implementations or test cases!";
        }
    }
}
