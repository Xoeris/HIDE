package com.xoeris.android.app.hide.activity;

import android.app.Activity;
import android.graphics.Typeface;

import java.util.Arrays;
import java.util.List;

import xime.ui.onboarding.XoerisGuideActivity;

/** HIDE's first run: 9 pages in HIDE's own shapes, permissions asked from the page that explains them. */
public class OnboardingActivity extends XoerisGuideActivity {
    @Override
    protected int accent() {
        return 0xFF4C8DFF;
    }

    @Override
    protected Look look() {
        return new Look(Edge.TERMINAL, Marks.PROMPT, 3, Typeface.MONOSPACE, 0xFF11151C);
    }

    @Override
    protected Class<? extends Activity> home() {
        return SplashActivity.class;
    }

    @Override
    protected List<Page> pages() {
        return Arrays.asList(
                new Page("Welcome to HIDE",
                        "A real code editor that fits in your hand."),
                new Page("Explore your project",
                        "Open folders and switch between files without losing your place."),
                new Page("Write comfortably",
                        "Syntax colours and an editor built for touch."),
                new Page("Terminal included",
                        "Build and run from the same window."),
                new Page("Preview the web",
                        "Check your pages in the built-in browser."),
                new Page("Ask the assistant",
                        "Get help with the code in front of you."),
                Page.ask(FILES, "Open your projects",
                        "HIDE needs All files access to read and save code anywhere on your phone."),
                Page.ask(NOTIFICATIONS, "Long tasks",
                        "Hear about builds and downloads when they end."),
                new Page("Start coding",
                        "Open a folder and go."));
    }

    @Override
    protected void draw(Sheet s, int page) {
        switch (page) {
            case 0: {
                s.box(30,48,260,200,4,Sheet.CARD); s.box(30,48,260,26,3,Sheet.HIGH); s.line(116,112,76,154,16,s.accent); s.line(76,154,116,196,16,s.accent); s.line(204,112,244,154,16,s.accent); s.line(244,154,204,196,16,s.accent); s.line(178,104,142,206,12,Sheet.WHITE); s.text(40,66,12,Sheet.WHITE,"main.cpp");
                break;
            }
            case 1: {
                s.box(30,36,92,228,3,Sheet.HIGH); s.box(128,36,162,228,3,Sheet.CARD); String[] n={"src/"," app.java"," util.py","web/"," index.html","README"}; for(int i=0;i<6;i++){s.box(36,48+i*28,80,22,2,i==2?s.soft:Sheet.HIGH); s.text(40,64+i*28,12,Sheet.WHITE,n[i]);} for(int i=0;i<8;i++)s.box(142+((i%3)*12),56+i*24,60+(i*31)%68,7,1,i%4==0?s.accent:Sheet.INK);
                break;
            }
            case 2: {
                s.box(30,40,260,220,3,Sheet.CARD); String[][] c={{"def"," greet(name):"},{"    if"," name:"},{"      print","(name)"},{"    return"," True"}}; for(int i=0;i<4;i++){float y=82+i*40; s.text(44,y,13,Sheet.INK,String.valueOf(i+1)); s.text(66,y,15,s.accent,c[i][0]); s.text(66+c[i][0].length()*9.2f,y,15,Sheet.WHITE,c[i][1]);} s.box(216,170,3,22,1,Sheet.WHITE); s.box(60,232,200,3,1,s.soft);
                break;
            }
            case 3: {
                s.box(30,30,260,108,3,Sheet.HIGH); for(int i=0;i<4;i++)s.box(46,48+i*22,90+(i*47)%120,7,1,Sheet.INK); s.box(30,144,260,126,3,Sheet.BLACK); s.box(30,144,260,3,1,s.accent); s.text(44,172,14,s.accent,"$ make run"); s.text(44,196,13,Sheet.WHITE,"compiling 12 files"); s.text(44,218,13,Sheet.WHITE,"linking..."); s.text(44,240,13,s.accent,"done in 2.1s"); s.box(44,250,10,14,0,Sheet.WHITE);
                break;
            }
            case 4: {
                s.box(30,40,260,220,10,Sheet.WHITE); s.box(30,40,260,34,8,Sheet.HIGH); s.dot(46,57,5,s.accent); s.box(62,48,214,18,9,Sheet.CARD); s.text(72,62,11,Sheet.WHITE,"localhost:8080"); s.box(48,92,224,54,4,s.soft); s.box(48,158,68,74,4,0xFFD5DAE2); s.box(126,158,68,74,4,0xFFD5DAE2); s.box(204,158,68,74,4,0xFFD5DAE2);
                break;
            }
            case 5: {
                s.box(30,40,210,66,4,Sheet.HIGH); s.text(46,68,13,Sheet.WHITE,"why does this crash?"); s.box(80,124,210,130,4,s.faint); s.box(80,124,4,130,0,s.accent); s.text(96,150,13,Sheet.WHITE,"index is off by one:"); s.box(96,164,178,36,2,Sheet.BLACK); s.text(106,187,13,s.accent,"i < n  not  i <= n"); s.box(96,214,120,7,1,Sheet.INK); s.box(96,232,150,7,1,Sheet.INK); s.poly(Sheet.HIGH,40,106,62,106,40,124);
                break;
            }
            case 6: {
                s.poly(s.soft,40,70,120,70,142,94,280,94,280,246,40,246); s.poly(s.accent,62,120,296,120,270,246,40,246); s.middle(166,196,34,Sheet.BLACK,"{ }"); s.box(194,34,56,70,3,Sheet.WHITE); s.text(202,74,12,Sheet.BLACK,".kt"); s.box(98,44,56,70,3,Sheet.HIGH); s.text(108,84,12,Sheet.WHITE,".rs");
                break;
            }
            case 7: {
                s.box(30,70,260,64,3,Sheet.HIGH); s.box(46,92,20,20,2,s.accent); s.text(80,100,13,Sheet.WHITE,"Build finished"); s.text(80,120,11,Sheet.INK,"app-release.apk"); s.box(30,148,260,64,3,Sheet.CARD); s.box(46,170,20,20,2,s.soft); s.box(80,170,150,7,1,Sheet.INK); s.box(80,188,190,6,1,Sheet.HIGH); s.box(80,188,126,6,1,s.accent); s.arc(268,50,22,6,0,300,s.accent);
                break;
            }
            case 8: {
                s.box(30,48,260,200,3,Sheet.BLACK); s.box(30,48,260,3,1,s.accent); s.text(52,96,15,s.accent,"$ hide ."); s.text(52,128,13,Sheet.WHITE,"workspace ready"); s.line(120,160,150,190,14,s.accent); s.line(150,190,212,148,14,s.accent); s.box(52,218,12,18,0,Sheet.WHITE); s.dot(274,64,5,s.soft);
                break;
            }
            default:
                break;
        }
    }
}
