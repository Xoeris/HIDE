package com.xoeris.android.app.hide.fragment;

import android.os.Bundle;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.widget.EditText;
import xime.ui.view.TextView;

import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import androidx.fragment.app.Fragment;

import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.core.DualarityEngine;
import com.xoeris.android.app.hide.model.DualarityMatch;
import com.xoeris.android.app.hide.activity.HomeActivity;

import xime.ui.bar.LinearProgressBar;

public class DualarityFragment extends Fragment {

    private EditText etSource, etTarget;
    private TextView tvScoreValue, tvSummary;
    private LinearProgressBar progressBar;

    @Nullable
    @Override
    public View onCreateView(@NonNull LayoutInflater inflater, @Nullable ViewGroup container, @Nullable Bundle savedInstanceState) {
        return inflater.inflate(R.layout.fragment_dualarity, container, false);
    }

    @Override
    public void onViewCreated(@NonNull View view, @Nullable Bundle savedInstanceState) {
        super.onViewCreated(view, savedInstanceState);

        etSource = view.findViewById(R.id.etDualaritySource);
        etTarget = view.findViewById(R.id.etDualarityTarget);
        tvScoreValue = view.findViewById(R.id.tvDualarityScoreValue);
        tvSummary = view.findViewById(R.id.tvDualarityMatchSummary);
        progressBar = view.findViewById(R.id.dualarityProgressBar);

        if (getActivity() instanceof HomeActivity) {
            ((HomeActivity) getActivity()).onFragmentAttached("Dualarity", view.findViewById(R.id.sine_dualarity), null);
        }

        view.findViewById(R.id.btnRunDualarity).setOnClickListener(v -> {
            String source = etSource.getText().toString();
            String target = etTarget.getText().toString();

            DualarityMatch match = DualarityEngine.compareDocuments(source, target);
            tvScoreValue.setText(String.format("%.1f%%", match.getSimilarityPercentage()));
            tvSummary.setText(match.getSummary());
            if (progressBar != null) {
                progressBar.setProgress((int) Math.round(match.getSimilarityPercentage()));
            }
        });
    }
}
