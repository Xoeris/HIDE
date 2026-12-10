package com.xoeris.android.app.hide.model;

public class DualarityMatch {
    private final double similarityPercentage;
    private final int totalSourceLines;
    private final int totalTargetLines;
    private final int matchedLines;
    private final String summary;

    public DualarityMatch(double similarityPercentage, int totalSourceLines, int totalTargetLines, int matchedLines, String summary) {
        this.similarityPercentage = similarityPercentage;
        this.totalSourceLines = totalSourceLines;
        this.totalTargetLines = totalTargetLines;
        this.matchedLines = matchedLines;
        this.summary = summary;
    }

    public double getSimilarityPercentage() {
        return similarityPercentage;
    }

    public int getTotalSourceLines() {
        return totalSourceLines;
    }

    public int getTotalTargetLines() {
        return totalTargetLines;
    }

    public int getMatchedLines() {
        return matchedLines;
    }

    public String getSummary() {
        return summary;
    }
}
