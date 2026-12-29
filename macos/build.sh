#!/usr/bin/env bash
set -euo pipefail

ROOT_DIR="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT_DIR"

APP_NAME="PowerXSS"
DIST_DIR="$ROOT_DIR/dist"
APP_BUNDLE="$DIST_DIR/$APP_NAME.app"
CONTENTS_DIR="$APP_BUNDLE/Contents"
MACOS_DIR="$CONTENTS_DIR/MacOS"
RES_DIR="$CONTENTS_DIR/Resources"

TARGET_ARCH="$(uname -m)"
if [ "${1:-}" = "--arch" ] && [ -n "${2:-}" ]; then
    TARGET_ARCH="$2"
    shift 2
fi
case "$TARGET_ARCH" in
    arm64|x86_64) ;;
    *)
        echo "Unsupported arch: $TARGET_ARCH (expected arm64 or x86_64)" >&2
        exit 1
        ;;
esac

mkdir -p "$DIST_DIR"
rm -f "$DIST_DIR/com.powerxss.helper"
if [ "$TARGET_ARCH" = "arm64" ]; then
    echo "[1/4] Building privileged SMC daemon (com.powerxss.helper)..."
    clang -O2 -Wall -Wextra -arch arm64 \
        "$ROOT_DIR/Helper/PowerXSSSafety.c" \
        "$ROOT_DIR/Helper/PowerXSSHelper.c" \
        -framework IOKit -framework CoreFoundation \
        -o "$DIST_DIR/com.powerxss.helper"
else
    echo "[1/4] Skipping com.powerxss.helper for $TARGET_ARCH (Hackintosh mode runs zero-root)."
fi

echo "[2/4] Building SwiftUI menu bar app ($APP_NAME, $TARGET_ARCH)..."
swift build -c release --arch "$TARGET_ARCH"
BIN_PATH="$(swift build -c release --arch "$TARGET_ARCH" --show-bin-path)/$APP_NAME"

echo "[3/4] Packaging app icon & assembling $APP_NAME.app..."
rm -rf "$APP_BUNDLE"
mkdir -p "$MACOS_DIR" "$RES_DIR"

cp -f "$BIN_PATH" "$MACOS_DIR/$APP_NAME"
chmod +x "$MACOS_DIR/$APP_NAME"
if [ -f "$DIST_DIR/com.powerxss.helper" ]; then
    cp -f "$DIST_DIR/com.powerxss.helper" "$RES_DIR/com.powerxss.helper"
    chmod +x "$RES_DIR/com.powerxss.helper"
    rm -f "$DIST_DIR/com.powerxss.helper"
fi

# Copy finalized brand assets (see brand/ICON.md)
if [ ! -f "$ROOT_DIR/brand/AppIcon.icns" ]; then
    ICONSET_DIR="$(mktemp -d)/AppIcon.iconset"
    mkdir -p "$ICONSET_DIR"
    for s in 16 32 128 256 512; do
        sips -z "$s" "$s" "$ROOT_DIR/brand/icon-1024.png" --out "$ICONSET_DIR/icon_${s}x${s}.png" >/dev/null
        sips -z "$((s*2))" "$((s*2))" "$ROOT_DIR/brand/icon-1024.png" --out "$ICONSET_DIR/icon_${s}x${s}@2x.png" >/dev/null
    done
    iconutil -c icns "$ICONSET_DIR" -o "$ROOT_DIR/brand/AppIcon.icns"
    rm -rf "$(dirname "$ICONSET_DIR")"
fi
cp -f "$ROOT_DIR/brand/AppIcon.icns" "$RES_DIR/AppIcon.icns"

cat > "$CONTENTS_DIR/Info.plist" <<'PLIST'
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
    <key>CFBundleDevelopmentRegion</key>
    <string>zh_CN</string>
    <key>CFBundleDisplayName</key>
    <string>PowerXSS</string>
    <key>CFBundleExecutable</key>
    <string>PowerXSS</string>
    <key>CFBundleIconFile</key>
    <string>AppIcon</string>
    <key>CFBundleIdentifier</key>
    <string>com.powerxss.app</string>
    <key>CFBundleInfoDictionaryVersion</key>
    <string>6.0</string>
    <key>CFBundleName</key>
    <string>PowerXSS</string>
    <key>CFBundlePackageType</key>
    <string>APPL</string>
    <key>CFBundleShortVersionString</key>
    <string>1.1.0</string>
    <key>CFBundleVersion</key>
    <string>3</string>
    <key>LSMinimumSystemVersion</key>
    <string>14.0</string>
    <key>LSUIElement</key>
    <true/>
    <key>NSHighResolutionCapable</key>
    <true/>
    <key>CFBundleURLTypes</key>
    <array>
        <dict>
            <key>CFBundleURLName</key>
            <string>com.powerxss.app.url</string>
            <key>CFBundleURLSchemes</key>
            <array>
                <string>powerxss</string>
            </array>
        </dict>
    </array>
</dict>
</plist>
PLIST

echo "[4/4] Signing $APP_BUNDLE (ad-hoc)..."
codesign --force --deep --sign - "$APP_BUNDLE"
echo "Arch: $(lipo -archs "$MACOS_DIR/$APP_NAME")"
echo "Done: $APP_BUNDLE"
