#!/bin/sh
# Builds a Release Jolta.app (Apple silicon, or universal with JOLTA_INTEL=1) signed with the
# Developer ID certificate and notarized, zips it into the update folder and regenerates the
# Sparkle appcast there.
#
#   scripts/release.sh 0.4.1                  test build for Koen's Macs, notarized
#   scripts/release.sh 0.4.1 --no-notarize    test build, a few minutes faster
#   scripts/release.sh 0.4.0 --public         public release on jolta.app
#
# A test build's feed is the private one on the tailnet: the launch agent app.jolta.updates
# serves ~/jolta-updates on 127.0.0.1:8447, and tailscale serve publishes that on port 8448.
# Its address is in ~/jolta-devid/feed-url, one line such as https://<host>.<tailnet>.ts.net:8448/mac/.
# A test build also carries JoltaTestBuild, so the Mac remembers that feed (Updater.swift).
#
# A public release's feed is https://jolta.app/updates/mac/appcast.xml. Its zips are kept in
# ~/jolta-updates/public/mac and uploaded to the R2 bucket jolta-releases, which the jolta.app
# Worker in site/ serves under the same paths. The latest one is also
# https://jolta.app/download/Jolta.zip. Uploading needs a wrangler login to the Cloudflare account
# in site/wrangler.jsonc. A public release goes into the test feed too, and becomes a
# GitHub release: the commit gets the tag v<version>, and the release lists the commits since the
# previous public one. It needs a clean working tree on a commit that is on GitHub's main.
#
# Both appcasts are signed with the EdDSA key in ~/jolta-devid; its public half is SUPublicEDKey
# in apple/Jolta-Info.plist. The OAuth clients the app carries come from
# ~/jolta-devid/oauth-clients.env, in the same form as the data folder's file.
# Notarization uses the notarytool keychain profile jolta-notary.
#
# With the Developer ID provisioning profile ~/jolta-devid/Jolta_Developer_ID.provisionprofile,
# the app gets the Time Sensitive notifications entitlement at signing and the profile embedded;
# macOS won't launch it with the entitlement and without the profile. scripts/check-profile.sh
# checks the profile first and says how to make one. Without the file, the app is signed as
# before, and urgent mail arrives as ordinary notifications. Send the first build with a new
# profile to the test feed and launch it on a Mac before making it public.
set -euo pipefail

VERSION=${1:?usage: scripts/release.sh <version> [--public | --no-notarize]}
shift
PUBLIC=0
NOTARIZE=1
for arg in "$@"; do
    case $arg in
        --public) PUBLIC=1 ;;
        --no-notarize) NOTARIZE=0 ;;
        *) echo "Unknown option $arg"; exit 1 ;;
    esac
done
[ $PUBLIC = 0 ] || [ $NOTARIZE = 1 ] || { echo "A public release is always notarized."; exit 1; }

BUILD=$(date +%Y%m%d%H%M)
DEVID=$HOME/jolta-devid
UPDATES=${JOLTA_UPDATES:-$HOME/jolta-updates/mac}
PUBLIC_UPDATES=${JOLTA_PUBLIC_UPDATES:-$HOME/jolta-updates/public/mac}
PUBLIC_URL=https://jolta.app/updates/mac/
SPARKLE_BIN=${SPARKLE_BIN:-$HOME/jolta-tools-sparkle/bin}
ED_KEY=${ED_KEY:-$DEVID/sparkle-ed25519-private.key}
FEED_FILE=${JOLTA_FEED_FILE:-$DEVID/feed-url}
CLIENTS=${JOLTA_CLIENTS_FILE:-$DEVID/oauth-clients.env}
PROFILE=${JOLTA_PROFILE:-$DEVID/Jolta_Developer_ID.provisionprofile}
[ -s "$FEED_FILE" ] || { echo "No feed address in $FEED_FILE."; exit 1; }
TEST_URL=$(tr -d '[:space:]' < "$FEED_FILE")

if [ $PUBLIC = 1 ]; then
    WRANGLER="$(cd "$(dirname "$0")/.." && pwd)/site/node_modules/.bin/wrangler"
    [ -x "$WRANGLER" ] || npm --prefix "$(dirname "$0")/../site" ci --no-fund --no-audit
    "$WRANGLER" whoami --config "$(dirname "$0")/../site/wrangler.jsonc" 2>&1 | grep "You are logged in" > /dev/null \
        || { echo "Log in to Cloudflare first: cd site && npx wrangler login"; exit 1; }
    [ -z "$(git -C "$(dirname "$0")" status --porcelain)" ] || { echo "Commit first: a public release is built from a clean tree."; exit 1; }
    git -C "$(dirname "$0")" fetch -q origin main --tags
    git -C "$(dirname "$0")" merge-base --is-ancestor HEAD origin/main || { echo "Push first: HEAD isn't on GitHub's main."; exit 1; }
    TAG_EXISTS=0
    if git -C "$(dirname "$0")" rev-parse -q --verify "refs/tags/v$VERSION" > /dev/null; then
        TAG_COMMIT=$(git -C "$(dirname "$0")" rev-parse "refs/tags/v$VERSION^{commit}")
        HEAD_COMMIT=$(git -C "$(dirname "$0")" rev-parse HEAD)
        [ "$TAG_COMMIT" = "$HEAD_COMMIT" ] || { echo "The tag v$VERSION exists already on another commit."; exit 1; }
        TAG_EXISTS=1
    fi
    FEED_URL=$PUBLIC_URL
    TEST_BUILD=
else
    FEED_URL=$TEST_URL
    TEST_BUILD=YES
fi

client() { sed -n "s/^$1=//p" "$CLIENTS" 2>/dev/null | tr -d '[:space:]'; }
JOLTA_GOOGLE_CLIENT_ID=$(client GOOGLE_CLIENT_ID)
JOLTA_GOOGLE_CLIENT_SECRET=$(client GOOGLE_CLIENT_SECRET)
JOLTA_MICROSOFT_CLIENT_ID=$(client MICROSOFT_CLIENT_ID)
[ -n "$JOLTA_GOOGLE_CLIENT_ID" ] && [ -n "$JOLTA_GOOGLE_CLIENT_SECRET" ] && [ -n "$JOLTA_MICROSOFT_CLIENT_ID" ] \
    || { echo "$CLIENTS needs GOOGLE_CLIENT_ID, GOOGLE_CLIENT_SECRET and MICROSOFT_CLIENT_ID."; exit 1; }
export JOLTA_GOOGLE_CLIENT_ID JOLTA_GOOGLE_CLIENT_SECRET JOLTA_MICROSOFT_CLIENT_ID

cd "$(dirname "$0")/.."
ROOT=$(pwd)
IDENTITY=$(security find-identity -v -p codesigning | awk -F'"' '/Developer ID Application/ {print $2; exit}')
[ -n "$IDENTITY" ] || { echo "No Developer ID Application certificate in the Keychain."; exit 1; }
[ -f "$ED_KEY" ] || { echo "No Sparkle signing key at $ED_KEY."; exit 1; }
if [ -e "$PROFILE" ]; then
    scripts/check-profile.sh "$PROFILE"
    TIME_SENSITIVE=1
else
    echo "No provisioning profile at $PROFILE, so this build has no Time Sensitive notifications; scripts/check-profile.sh $PROFILE says how to make one."
    TIME_SENSITIVE=0
fi
# A published version is never rebuilt: its appcast entry is signed for the old zip.
[ ! -e "$UPDATES/Jolta-$VERSION.zip" ] || { echo "Jolta $VERSION is already published; pick a new version."; exit 1; }
[ ! -e "$PUBLIC_UPDATES/Jolta-$VERSION.zip" ] || { echo "Jolta $VERSION is already public; pick a new version."; exit 1; }

# Apple silicon only while iterating; JOLTA_INTEL=1 builds the universal app.
ARCHS=arm64
[ "${JOLTA_INTEL:-0}" = 1 ] && ARCHS="arm64 x86_64"
scripts/build-core.sh --release

DERIVED="$ROOT/target/xcode-release"
xcodebuild -project apple/Jolta.xcodeproj -scheme Jolta -configuration Release \
    -derivedDataPath "$DERIVED" \
    ARCHS="$ARCHS" ONLY_ACTIVE_ARCH=NO \
    MARKETING_VERSION="$VERSION" CURRENT_PROJECT_VERSION="$BUILD" \
    JOLTA_FEED_URL="${FEED_URL}appcast.xml" JOLTA_TEST_BUILD="$TEST_BUILD" \
    CODE_SIGN_STYLE=Manual CODE_SIGN_IDENTITY="$IDENTITY" DEVELOPMENT_TEAM=RWQLHW7V7V \
    OTHER_CODE_SIGN_FLAGS=--timestamp CODE_SIGN_INJECT_BASE_ENTITLEMENTS=NO \
    build | grep -E "error:|BUILD (SUCCEEDED|FAILED)"

APP="$DERIVED/Build/Products/Release/Jolta.app"
# A build without the feed address could never update itself again.
FEED_IN_APP=$(/usr/libexec/PlistBuddy -c "Print :SUFeedURL" "$APP/Contents/Info.plist")
[ "$FEED_IN_APP" = "${FEED_URL}appcast.xml" ] || { echo "The app's SUFeedURL is '$FEED_IN_APP', not the feed."; exit 1; }
# A build without the OAuth clients can't add a Gmail or Microsoft 365 account on a new Mac.
grep -rqaF "$JOLTA_GOOGLE_CLIENT_ID" "$APP/Contents/MacOS" "$APP/Contents/Frameworks" \
    || { echo "The app doesn't carry the Google OAuth client."; exit 1; }

# Xcode re-signs Sparkle.framework but not the helpers inside it; sign them
# inside-out with our identity, as Sparkle's documentation describes.
SPARKLE="$APP/Contents/Frameworks/Sparkle.framework/Versions/B"
sign() { codesign --force --timestamp --options runtime --sign "$IDENTITY" "$@"; }
sign "$SPARKLE/XPCServices/Installer.xpc"
sign --preserve-metadata=entitlements "$SPARKLE/XPCServices/Downloader.xpc"
sign "$SPARKLE/Autoupdate"
sign "$SPARKLE/Updater.app"
sign "$APP/Contents/Frameworks/Sparkle.framework"
sign --entitlements apple/jolta-mcp.entitlements "$APP/Contents/MacOS/jolta-mcp"
sign --entitlements apple/jolta-ai.entitlements "$APP/Contents/MacOS/jolta-ai"
# The command-line tool runs outside the sandbox, as the user, under the identifier of scripts/build-cli.sh.
sign --identifier app.jolta.cli "$APP/Contents/Helpers/jolta"
if [ $TIME_SENSITIVE = 1 ]; then
    # Xcode signs with apple/Jolta.entitlements, which Debug builds share; Time Sensitive and the
    # identifiers the profile matches on are added here, with the profile that allows them.
    ENTITLEMENTS=$(mktemp)
    codesign -d --entitlements :- "$APP" > "$ENTITLEMENTS" 2>/dev/null
    /usr/libexec/PlistBuddy -c "Add :com.apple.application-identifier string RWQLHW7V7V.app.jolta.mac" \
        -c "Add :com.apple.developer.team-identifier string RWQLHW7V7V" \
        -c "Add :com.apple.developer.usernotifications.time-sensitive bool true" "$ENTITLEMENTS"
    cp "$PROFILE" "$APP/Contents/embedded.provisionprofile"
    sign --entitlements "$ENTITLEMENTS" "$APP"
    rm -f "$ENTITLEMENTS"
else
    sign --preserve-metadata=entitlements "$APP"
fi
codesign --verify --deep --strict "$APP"
[ $TIME_SENSITIVE = 0 ] || codesign -d --entitlements - "$APP" 2>/dev/null | grep -q usernotifications.time-sensitive \
    || { echo "The app isn't signed with the Time Sensitive entitlement."; exit 1; }

if [ $NOTARIZE = 1 ]; then
    WORK=$(mktemp -d)
    ditto -c -k --keepParent "$APP" "$WORK/Jolta.zip"
    echo "Notarizing; Apple usually answers within a few minutes."
    xcrun notarytool submit "$WORK/Jolta.zip" --keychain-profile jolta-notary --wait --timeout 30m \
        --output-format json > "$WORK/result.json" || true
    STATUS=$(plutil -extract status raw "$WORK/result.json" 2>/dev/null || echo unknown)
    if [ "$STATUS" != Accepted ]; then
        echo "Notarization: $STATUS"
        ID=$(plutil -extract id raw "$WORK/result.json" 2>/dev/null || true)
        [ -z "$ID" ] || xcrun notarytool log "$ID" --keychain-profile jolta-notary
        exit 1
    fi
    xcrun stapler staple "$APP"
    spctl --assess --type execute "$APP"
    rm -rf "$WORK"
fi

mkdir -p "$UPDATES"
ZIP="$UPDATES/Jolta-$VERSION.zip"
ditto -c -k --sequesterRsrc --keepParent "$APP" "$ZIP"
"$SPARKLE_BIN/generate_appcast" --ed-key-file "$ED_KEY" --download-url-prefix "$TEST_URL" "$UPDATES"

if [ $PUBLIC = 1 ]; then
    mkdir -p "$PUBLIC_UPDATES"
    STAMP=$(mktemp)
    cp "$ZIP" "$PUBLIC_UPDATES/"
    "$SPARKLE_BIN/generate_appcast" --ed-key-file "$ED_KEY" --download-url-prefix "$PUBLIC_URL" "$PUBLIC_UPDATES"
    put() { "$WRANGLER" r2 object put "jolta-releases/$1" --file "$2" --remote --config site/wrangler.jsonc > /dev/null; }
    # The new zip and any delta generate_appcast made go up before the appcast that points at them.
    put "updates/mac/Jolta-$VERSION.zip" "$ZIP"
    find "$PUBLIC_UPDATES" -type f -newer "$STAMP" ! -path "*/old_updates/*" ! -name appcast.xml ! -name "Jolta-$VERSION.zip" | while read -r FILE; do
        put "updates/mac/${FILE#"$PUBLIC_UPDATES"/}" "$FILE"
    done
    put updates/mac/appcast.xml "$PUBLIC_UPDATES/appcast.xml"
    put download/Jolta.zip "$ZIP"
    rm -f "$STAMP"
    curl -fsS "${PUBLIC_URL}appcast.xml" | grep "sparkle:shortVersionString>$VERSION<" > /dev/null \
        || { echo "jolta.app doesn't serve $VERSION in its appcast."; exit 1; }
    curl -fsSI https://jolta.app/download/Jolta.zip > /dev/null \
        || { echo "jolta.app doesn't serve the download."; exit 1; }

    if gh release view "v$VERSION" > /dev/null 2>&1; then
        gh release upload "v$VERSION" "$ZIP" --clobber
    else
        PREVIOUS=$(git describe --tags --abbrev=0 --match 'v*' --exclude "v$VERSION" HEAD 2>/dev/null || true)
        NOTES=$(mktemp)
        {
            echo "Downloads:"
            echo "- Mac (Apple silicon, macOS 15.4 or later): https://jolta.app/download/Jolta.zip"
            echo "- Windows x64 (Windows 10 or 11): https://jolta.app/download/Jolta-x64.appinstaller (portable: https://jolta.app/download/Jolta-x64-portable.zip)"
            echo "- Windows ARM64 (Windows 10 or 11): https://jolta.app/download/Jolta-arm64.appinstaller (portable: https://jolta.app/download/Jolta-arm64-portable.zip)"
            echo
            echo "Installed copies update themselves."
            if [ -n "$PREVIOUS" ]; then
                echo
                echo "Changes since ${PREVIOUS#v}:"
                echo
                git log --no-merges --reverse --format='- %s' "$PREVIOUS..HEAD"
            fi
        } > "$NOTES"
        if [ "$TAG_EXISTS" = 0 ]; then
            git tag "v$VERSION" HEAD
            git push -q origin "v$VERSION"
        fi
        gh release create "v$VERSION" "$ZIP" --title "Jolta $VERSION" --notes-file "$NOTES" --verify-tag
        rm -f "$NOTES"
    fi
    echo "Jolta $VERSION (build $BUILD) is public: ${PUBLIC_URL}appcast.xml, https://jolta.app/download/Jolta.zip and GitHub"
else
    echo "Jolta $VERSION (build $BUILD) published to the test feed: ${TEST_URL}appcast.xml"
fi
