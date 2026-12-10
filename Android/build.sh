#!/system/bin/sh
set -eu
set -o pipefail
[ "$(id -u)" = 0 ] || { echo 'Run with su.' >&2; exit 1; }
apps_dir=/storage/emulated/0/Xoeris/.projects/Applications
app_arg="HIDE"
mode=${1:-}
case "$mode" in ''|--build-only) ;; *) echo 'Unknown option.' >&2; exit 1 ;; esac
case "$app_arg" in
    "$apps_dir"/*) project_dir=$app_arg ;;
    */*) echo 'Use an application name or its full Applications path.' >&2; exit 1 ;;
    *) project_dir="$apps_dir/$app_arg" ;;
esac
if [ -d "$project_dir/Android" ]; then project_dir="$project_dir/Android"; fi
[ -f "$project_dir/settings.gradle" ] || [ -f "$project_dir/settings.gradle.kts" ] || { echo "Gradle project not found: $project_dir" >&2; exit 1; }
PATH=/data/data/com.tom.rv2ide/files/usr/bin:/system/bin
JAVA_HOME=/data/user/0/com.tom.rv2ide/files/usr/lib/jvm/java-21-openjdk
# Share the working standalone cache, separate from the IDE cache.
GRADLE_USER_HOME=/data/data/com.termux/files/home/.cache/musify-gradle
ANDROID_HOME=/data/user/0/com.tom.rv2ide/files/home/android-sdk
ANDROID_SDK_ROOT=$ANDROID_HOME
TMPDIR=/data/data/com.termux/files/usr/tmp
export PATH JAVA_HOME GRADLE_USER_HOME ANDROID_HOME ANDROID_SDK_ROOT TMPDIR
mkdir -p "$GRADLE_USER_HOME"
gradle_launcher=/data/user/0/com.tom.rv2ide/files/home/.gradle/wrapper/dists/gradle-9.6.0-bin/42k10rwplmzkhuboz9kdazi7s/gradle-9.6.0/bin/gradle
[ -f "$gradle_launcher" ] || { echo 'Installed Gradle 9.6.0 not found.' >&2; exit 1; }
command -v jq >/dev/null || { echo 'The IDE jq package is required.' >&2; exit 1; }
cd "$project_dir"
# Preserve desktop-specific JVM selection before using the installed Android JDK.
criteria_file=gradle/gradle-daemon-jvm.properties
if [ -f "$criteria_file" ]; then
    backup_file="$criteria_file.before-android-build-$(date +%Y%m%d-%H%M%S)-$$"
    mv "$criteria_file" "$backup_file"
    echo "Backed up desktop JVM criteria: $backup_file"
fi
# Shared native libraries need the Android CMake installation, not desktop tools.
if [ -x /data/data/com.tom.rv2ide/files/usr/bin/cmake ]; then
    if [ ! -f local.properties ] || ! tr -d '\r' < local.properties | grep -qx 'cmake.dir=/data/data/com.tom.rv2ide/files/usr'; then
        if [ -f local.properties ]; then
            cp -p local.properties "local.properties.before-android-build-$(date +%Y%m%d-%H%M%S)-$$"
        fi
        printf '\ncmake.dir=/data/data/com.tom.rv2ide/files/usr\n' >> local.properties
    fi
fi
echo "Building Release: ${project_dir##*/}"
sh "$gradle_launcher" :app:assembleRelease \
    -Dorg.gradle.java.home="$JAVA_HOME" \
    -Pandroid.enableResourceOptimizations=false \
    -Pandroid.aapt2FromMavenOverride=/data/user/0/com.tom.rv2ide/files/home/.androidide/aapt2 \
    --no-daemon --max-workers=2 --no-parallel --console=plain 2>&1 | tee build-termux.log
apk_dir="$project_dir/app/build/outputs/apk/release"
metadata_file="$apk_dir/output-metadata.json"
[ -f "$metadata_file" ] || { echo 'Release output metadata is missing.' >&2; exit 1; }
jq -e '.variantName == "release"' "$metadata_file" >/dev/null || { echo 'Unexpected build variant.' >&2; exit 1; }
package_name=$(jq -er '.applicationId' "$metadata_file")
apk_name=$(jq -r '.elements | (map(select(any(.filters[]?; .filterType == "ABI" and .value == "arm64-v8a")))[0] // map(select((.filters | length) == 0))[0]) | .outputFile // empty' "$metadata_file")
[ -n "$apk_name" ] || { echo 'No ARM64 or universal Release APK found.' >&2; exit 1; }
case "$apk_name" in */*|..|'') echo 'Invalid APK filename in metadata.' >&2; exit 1 ;; esac
apk_file="$apk_dir/$apk_name"
[ -f "$apk_file" ] || { echo "Release APK missing: $apk_file" >&2; exit 1; }
signer_jar="$ANDROID_HOME/build-tools/36.0.0/lib/apksigner.jar"
[ -f "$signer_jar" ] || { echo "APK verifier missing: $signer_jar" >&2; exit 1; }
echo "Validating Release APK: $apk_name"
if ! "$JAVA_HOME/bin/java" -jar "$signer_jar" verify --verbose "$apk_file"; then
    echo 'APK validation failed. Configure a release signing key if this APK is unsigned.' >&2
    exit 1
fi
[ "$mode" != --build-only ] || { echo "Validated Release APK: $apk_file"; exit 0; }
android_user=$(/system/bin/am get-current-user)
apk_size=$(/system/bin/stat -c %s "$apk_file")
echo "Installing: $package_name"
if install_result=$(/system/bin/pm install -r --user "$android_user" -S "$apk_size" < "$apk_file" 2>&1); then
    echo "$install_result"
else
    echo "$install_result" >&2
    exit 1
fi
echo "$install_result" | grep -q '^Success' || exit 1

echo "Release installed: $package_name. Use the corresponding run script to launch it."
