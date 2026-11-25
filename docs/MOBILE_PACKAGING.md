# Heimdall Mobile Application, PWA & Android Packaging Guide

This document describes the Progressive Web App (PWA) capabilities and the two ways to wrap it in an Android app (Trusted Web Activity / Capacitor). Neither wrapper exists in the repository yet: there is no APK build.

---

## 1. PWA & Field Hardware Capabilities

Heimdall Web operates as an installable Progressive Web Application (PWA) optimized for mobile viewports, industrial tablets, and ruggedized handheld scanners (e.g. Zebra TC52 / Honeywell ScanPal).

### Key Mobile Capabilities

- **Offline Caching**: Service worker precaches active floor tickets and spare parts catalogs for operation in Wi-Fi blackspots.
- **Hardware Scanning**: Utilizes the native browser `BarcodeDetector` API with fallback to WASM scanning, providing camera torch control, 880Hz audio feedback, and haptic vibration.
- **Touch Workflows**: Swipe-right gestures advance maintenance ticket lifecycle (`Open` -> `InProgress` -> `Resolved`), swipe-left marks tickets `Pending`.
- **Web Push API**: Instant alerts for emergency line stoppages, critical robot alarms, and technician ticket assignments.

---

## 2. Android Wrapper Options: TWA vs. Capacitor

### Option A: Trusted Web Activity (TWA) with Bubblewrap (Recommended for Pure Web)

A Trusted Web Activity opens the Heimdall PWA inside an Android app shell using Chrome Custom Tabs without URL bars or browser controls.

- **Prerequisites**: `bubblewrap` CLI or Node package `@bubblewrap/cli`.
- **Digital Asset Links**: Requires `/.well-known/assetlinks.json` hosted on the Heimdall server matching the Android signing key SHA-256 fingerprint.

### Option B: Capacitor Wrapper (Recommended for Deep Hardware Integration)

Capacitor wraps the web assets inside a native Android Studio project:

```bash
npm install @capacitor/core @capacitor/android
npx cap init "Heimdall Field" "io.heimdall.field"
npx cap add android
```

---

## 3. Building

The PWA is the web frontend's production build (`cd src/frontend/web && bun x nuxi build`; never next to a
running `nuxt dev`, which shares `.nuxt`: build in a worktree, Developer Guide section 3.8). An Android package
needs one of the wrappers above first (a Bubblewrap / Capacitor project and its signing key); the repository has
no Android build recipe or container until then.
