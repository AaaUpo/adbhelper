package com.aaaupo.adbhelper;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.os.Bundle;
import android.util.Base64;
import android.util.Log;

import java.nio.charset.StandardCharsets;

public final class ClipboardActivity extends Activity {
    private static final String TAG = "AdbBuddyClipboard";

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);

        try {
            String encoded = getIntent().getStringExtra("text64");
            if (encoded != null) {
                byte[] decoded = Base64.decode(encoded, Base64.DEFAULT);
                String text = new String(decoded, StandardCharsets.UTF_8);
                ClipboardManager clipboard =
                        (ClipboardManager) getSystemService(CLIPBOARD_SERVICE);
                if (clipboard != null) {
                    clipboard.setPrimaryClip(ClipData.newPlainText("ADB Buddy", text));
                }
            }
        } catch (Exception exception) {
            Log.e(TAG, "Could not update the Android clipboard", exception);
        } finally {
            finish();
        }
    }
}