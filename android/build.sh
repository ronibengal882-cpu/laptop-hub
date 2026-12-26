#!/bin/bash
# Builds LaptopHub.apk with the Android SDK tools only.
set -euo pipefail
cd "$(dirname "$0")"
sdk="${ANDROID_HOME:?}"
tools=$(ls -d "$sdk"/build-tools/3[4-9].* | sort -V | tail -1)
jar=$(ls -d "$sdk"/platforms/android-3[4-9] | sort -V | tail -1)/android.jar
echo "$tools $jar"
rm -rf out && mkdir -p out/classes out/dex
"$tools/aapt2" compile --dir res -o out/res.zip
"$tools/aapt2" link -I "$jar" --manifest AndroidManifest.xml --min-sdk-version 23 --target-sdk-version 34 -o out/base.apk out/res.zip
javac -nowarn -encoding UTF-8 -source 8 -target 8 -bootclasspath "$jar:$tools/core-lambda-stubs.jar" -d out/classes src/*.java
"$tools/d8" --release --min-api 23 --lib "$jar" --output out/dex $(find out/classes -name '*.class')
(cd out/dex && zip -q ../base.apk classes.dex)
"$tools/zipalign" -f 4 out/base.apk out/aligned.apk
# a throw-away key: every version has a new one, so a new version is installed after removing the old one
keytool -genkeypair -keystore out/key.p12 -storetype PKCS12 -storepass laptophub -alias k -keyalg RSA -keysize 2048 -validity 10000 -dname CN=LaptopHub
"$tools/apksigner" sign --ks out/key.p12 --ks-pass pass:laptophub --out LaptopHub.apk out/aligned.apk
ls -l LaptopHub.apk
