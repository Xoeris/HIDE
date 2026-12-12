package com.xoeris.android.app.hide.fragment;

import android.os.Bundle;
import android.view.LayoutInflater;
import android.view.View;
import android.view.ViewGroup;
import android.widget.EditText;

import androidx.annotation.NonNull;
import androidx.annotation.Nullable;
import com.xoeris.android.app.hide.manager.ThemeManager;
import androidx.fragment.app.Fragment;

import xime.ui.common.Dropdown;
import com.xoeris.android.app.hide.R;
import com.xoeris.android.app.hide.core.AssistantAIEngine;
import com.xoeris.android.app.hide.activity.HomeActivity;

public class SettingsFragment extends Fragment {

    @Nullable
    @Override
    public View onCreateView(@NonNull LayoutInflater inflater, @Nullable ViewGroup container, @Nullable Bundle savedInstanceState) {
        return inflater.inflate(R.layout.fragment_settings, container, false);
    }

    @Override
    public void onViewCreated(@NonNull View view, @Nullable Bundle savedInstanceState) {
        super.onViewCreated(view, savedInstanceState);

        if (getActivity() instanceof HomeActivity) {
            ((HomeActivity) getActivity()).onFragmentAttached("Settings", view.findViewById(R.id.settings_scroll), null);
        }

        ThemeManager themeManager = ThemeManager.getInstance(requireContext());
        Dropdown dropdownTheme = view.findViewById(R.id.dropdown_theme);
        dropdownTheme.setItems(new String[]{"Light", "Dark", "System"});
        dropdownTheme.setSelection(themeManager.getThemeMode());
        dropdownTheme.setOnItemSelectedListener((position, item) -> {
            if (position != themeManager.getThemeMode()) {
                themeManager.setThemeMode(position);
                themeManager.applyTheme();
            }
        });

        View etEndpoint = view.findViewById(R.id.etAssistantEndpoint);
        View etModel = view.findViewById(R.id.etAssistantModel);

        AssistantAIEngine assistant = AssistantAIEngine.getInstance();
        if (etEndpoint instanceof xime.ui.common.TextField) {
            xime.ui.common.TextField tf = (xime.ui.common.TextField) etEndpoint;
            tf.setText(assistant.getEndpoint());
            if (tf.getEditText() != null) {
                tf.getEditText().setOnFocusChangeListener((v, hasFocus) -> {
                    if (!hasFocus) assistant.setEndpoint(tf.getText().trim());
                });
            }
        } else if (etEndpoint instanceof EditText) {
            EditText et = (EditText) etEndpoint;
            et.setText(assistant.getEndpoint());
            et.setOnFocusChangeListener((v, hasFocus) -> {
                if (!hasFocus) assistant.setEndpoint(et.getText().toString().trim());
            });
        }

        if (etModel instanceof xime.ui.common.TextField) {
            xime.ui.common.TextField tf = (xime.ui.common.TextField) etModel;
            tf.setText(assistant.getModelName());
            if (tf.getEditText() != null) {
                tf.getEditText().setOnFocusChangeListener((v, hasFocus) -> {
                    if (!hasFocus) assistant.setModelName(tf.getText().trim());
                });
            }
        } else if (etModel instanceof EditText) {
            EditText et = (EditText) etModel;
            et.setText(assistant.getModelName());
            et.setOnFocusChangeListener((v, hasFocus) -> {
                if (!hasFocus) assistant.setModelName(et.getText().toString().trim());
            });
        }

        xime.ui.common.Switch switchTabletMode = view.findViewById(R.id.switch_tablet_mode);
        xime.ui.onboarding.IconSplash.addSettingAfter(switchTabletMode);
        if (switchTabletMode != null) {
            switchTabletMode.setChecked(xime.ui.tablet.TabletModeManager.isEnabled(requireContext()));
            switchTabletMode.setOnCheckedChangeListener((b, isChecked) -> {
                xime.ui.tablet.TabletModeManager.setEnabled(requireContext(), isChecked);
                android.widget.Toast.makeText(requireContext(), isChecked ? "Tablet Mode enabled" : "Tablet Mode disabled", android.widget.Toast.LENGTH_SHORT).show();
            });
        }
    }
}

