package com.knikt.apltv;

import android.content.Intent;

/** Host JVM checks for Android APK installer launch flags. */
public final class InstallerChecks {
    public static void main(String[] args) {
        int flags = MainActivity.ApkInstaller.launchFlags();
        if ((flags & Intent.FLAG_GRANT_READ_URI_PERMISSION) == 0) {
            throw new AssertionError("APK installer intent must grant URI read permission");
        }
        if ((flags & Intent.FLAG_ACTIVITY_NEW_TASK) == 0) {
            throw new AssertionError("APK installer intent must start in its own task");
        }
        if ((flags & Intent.FLAG_ACTIVITY_CLEAR_TASK) == 0) {
            throw new AssertionError("APK installer intent must clear any stale installer task");
        }
        System.out.println("APK installer fresh-task intent flag checks passed");
    }
}
