package com.xoeris.android.app.hide.core;

import com.xoeris.android.app.hide.model.DualarityMatch;

import java.util.HashSet;
import java.util.Set;

public class DualarityEngine {

    public static DualarityMatch compareDocuments(String source, String target) {
        if (source == null) source = "";
        if (target == null) target = "";

        String[] sourceLines = source.split("\\r?\\n");
        String[] targetLines = target.split("\\r?\\n");

        Set<String> targetSet = new HashSet<>();
        for (String t : targetLines) {
            String trimmed = t.trim();
            if (!trimmed.isEmpty()) {
                targetSet.add(trimmed);
            }
        }

        int matched = 0;
        int nonEmptySource = 0;

        for (String s : sourceLines) {
            String trimmed = s.trim();
            if (!trimmed.isEmpty()) {
                nonEmptySource++;
                if (targetSet.contains(trimmed)) {
                    matched++;
                }
            }
        }

        double similarity = 0.0;
        if (nonEmptySource > 0) {
            similarity = (double) matched / (double) nonEmptySource * 100.0;
        }

        String summary = String.format("Analyzed %d source lines and %d reference lines. %d matching blocks identified.",
                sourceLines.length, targetLines.length, matched);

        return new DualarityMatch(similarity, sourceLines.length, targetLines.length, matched, summary);
    }
}
