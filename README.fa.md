# SBM · Sing-box Manager v0.2.3

[English](README.md) · [دانلود نسخه 0.2.3](https://github.com/NimaZare/SBM/releases/tag/v0.2.3)

## ۱. نصب

**پیش‌نیازها:** سرور تازه Ubuntu 22.04 یا 24.04 با معماری x64، ‏systemd، دسترسی root در Bash، ‏curl، دامنه متصل به IP سرور و پورت‌های آزاد TCP 80/443. پورت SSH را در فایروال پنل سرور باز نگه دار. اگر از CDN استفاده می‌کنی، برای دریافت گواهی اولیه پراکسی (ابر) را موقتاً خاموش کن.

دستور زیر را با دسترسی root اجرا کن. نصب‌کننده ابتدا صحت دانلود را بررسی و سپس سرویس‌های لازم را نصب و راه‌اندازی می‌کند.

```bash
bash -c 'set -e; umask 077; f=$(mktemp); cleanup() { rm -f -- "$f"; }; trap cleanup EXIT; curl --proto "=https" --proto-redir "=https" -fsSL --retry 2 --connect-timeout 15 --max-time 120 -o "$f" "$1" || { echo "SBM: installer download failed" >&2; exit 1; }; test -s "$f" || { echo "SBM: empty installer" >&2; exit 1; }; printf "%s  %s\n" "$2" "$f" | sha256sum -c --status - || { echo "SBM: installer checksum mismatch" >&2; exit 1; }; bash -n "$f" || { echo "SBM: invalid installer" >&2; exit 1; }; bash "$f"' _ 'https://github.com/NimaZare/SBM/releases/download/v0.2.3/install.sh' '12ca0afb62cae8c61d117e71403021d3f15ddda788288f9f9ee3566116d22dc6'
```

دامنه و پورت واقعی SSH را وارد کن. تغییرات فایروال را بررسی و با `APPLY` تأیید کن. اگر پیام تأیید ورود دیدی، پنجره دوم SSH را باز کن و پس از ورود موفق، ظرف ۱۵۰ ثانیه `SSH-OK` را وارد کن. نشست اول را تا موفقیت ورود دوم باز نگه دار.

وضعیت نصب را بررسی کن:

```bash
sbm status
```

```bash
sbm public-check
```

کانفیگ کاربر اول را دریافت کن (اطلاعات اتصال را خصوصی نگه دار):

```bash
sbm export alpha
```

اگر از CDN استفاده می‌کنی، پس از موفقیت TLS مستقیم، پراکسی را با HTTPS تا مبدأ و پشتیبانی WebSocket روشن کن و دوباره `sbm public-check` بزن.

## ۲. ارتقا

اگر SBM نسخه 0.2.2 روی سرور نصب است، دستورهای زیر را با دسترسی root اجرا کن. از نصب‌کننده سرور تازه استفاده نکن. اگر همین حالا نسخه 0.2.3 داری، نیازی به ارتقا نیست.

**بکاپ** بگیر و فایل بکاپ و گذرواژه را امن نگه دار:

```bash
sbm backup create
```

بسته اجرایی را دانلود کن:

```bash
curl -fsSL https://github.com/NimaZare/SBM/releases/download/v0.2.3/SBM-v0.2.3-linux-x64.zip -o /root/SBM-v0.2.3-linux-x64.zip
```

فایل بررسی صحت بسته را کنار آن دانلود کن:

```bash
curl -fsSL https://github.com/NimaZare/SBM/releases/download/v0.2.3/SBM-v0.2.3-linux-x64.zip.sha256 -o /root/SBM-v0.2.3-linux-x64.zip.sha256
```

ارتقا را اجرا کن (SBM صحت بسته را بررسی می‌کند و در صورت شکست برای بازگشت تلاش می‌کند):

```bash
sbm upgrade /root/SBM-v0.2.3-linux-x64.zip
```

نسخه و سلامت سرویس را بررسی کن:

```bash
sbm --version
```

```bash
sbm status
```

```bash
sbm public-check
```
