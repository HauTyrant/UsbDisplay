# USB Display – dùng điện thoại / máy tính bảng Android làm màn hình phụ qua cáp USB

Gồm 2 app:

| Thành phần | Công nghệ | Vai trò |
|---|---|---|
| `UsbDisplay.exe` (PC, Windows 10/11) | C# .NET 8+ WinForms, ffmpeg | Chụp màn hình (ảo), mã hoá phần cứng, gửi qua USB, nhận cảm ứng |
| `UsbDisplay.apk` (Android 7.0+) | Java, MediaCodec | Giải mã phần cứng độ trễ thấp, hiển thị toàn màn hình, gửi cảm ứng về PC |

Ngoài ra có chiều ngược lại – **chiếu màn hình điện thoại lên PC** kèm âm thanh (xem mục [Chiếu điện thoại lên PC](#chiếu-điện-thoại-lên-pc-kèm-âm-thanh-ghi-bằng-obs)).

## Kiến trúc

```
 Windows                                                         Android
 ┌──────────────────────┐   ┌──────────────────────────┐        ┌──────────────────────────┐
 │ Virtual Display      │   │ ffmpeg (tiến trình con)  │        │ LocalServerSocket        │
 │ Driver (IddCx)       │──▶│ ddagrab  (GPU, D3D11)    │        │ "usbdisplay"             │
 │ = màn hình RỜI thật  │   │  └▶ NVENC/AMF/QSV        │        │  └▶ MediaCodec HW        │
 │ WxH @ Hz của thiết bị│   │     (ultra-low-latency)  │        │     (KEY_LOW_LATENCY…)   │
 └──────────────────────┘   │  └▶ FLV → stdout         │        │  └▶ SurfaceView          │
                            └────────────┬─────────────┘        │     (mode Hz cao nhất)   │
 UsbDisplay.exe: tách từng access unit ──┘                      └────────────┬─────────────┘
   → Annex-B, gửi ngay (TCP_NODELAY) ──── adb forward (USB) ─────────────────┘
   ── âm thanh: WASAPI loopback → PCM ──▶ cùng socket ──▶ AudioTrack (low-latency)
   ◀── cảm ứng đa điểm / chuột ────────── cùng socket, chiều ngược lại ◀──────┘
   → Synthetic Pointer (cảm ứng) / SendInput (chuột) lên đúng màn hình
```

### Các tối ưu độ trễ

* **Không copy qua CPU**: `ddagrab` lấy frame bằng Desktop Duplication API dưới dạng texture D3D11, đưa thẳng vào encoder phần cứng của đúng GPU sở hữu màn hình đó.
* **Chụp theo sự kiện, không theo đồng hồ**: `ddagrab` mặc định ngủ theo bộ hẹn giờ 15,6 ms của Windows nên ở 144 Hz chỉ đạt ~80 fps. App đặt trần `framerate = 2×Hz` + `dup_frames=0` → mỗi frame được lấy ngay khi DWM vẽ xong, đạt đủ tần số quét (đo trên RTX 3050 / màn 144 Hz: 84 → ~155 fps).
* **Encoder chế độ ultra-low-latency**: NVENC `-preset p1 -tune ull -zerolatency 1 -delay 0 -rc-lookahead 0 -bf 0`, AMF `-usage ultralowlatency`, QSV `-async_depth 1 -low_delay_brc 1`. Không B-frame, không lookahead, GOP vô hạn (không có keyframe lớn định kỳ), CBR với VBV ~3 frame → kích thước frame đều.
* **Không chờ frame kế tiếp để biết ranh giới frame**: ffmpeg xuất FLV (`-flush_packets 1`), mỗi gói có độ dài → app PC gửi từng frame ngay khi encoder trả ra (luồng H.264/HEVC thô sẽ trễ thêm 1 frame).
* **Truyền qua USB bằng adb forward tới Unix socket** (giống scrcpy), `TCP_NODELAY`, 1 socket song công.
* **Phía Android**: chọn decoder phần cứng hỗ trợ `FEATURE_LowLatency`, bật `KEY_LOW_LATENCY`, `KEY_PRIORITY=0`, `KEY_OPERATING_RATE=32767` (buộc decoder chạy xung nhịp tối đa – trên Dimensity 8300 giảm thời gian giải mã từ ~14 ms xuống ~8 ms) và các cờ riêng của Qualcomm/Exynos/Kirin/Amlogic; luồng output riêng ưu tiên `URGENT_DISPLAY`, **luôn chỉ hiển thị frame mới nhất** (bỏ frame cũ nếu bị dồn).
* **Tần số quét tối đa**: app chọn `Display.Mode` có nhiều điểm ảnh nhất rồi Hz cao nhất (`preferredDisplayModeId`), gọi `Surface.setFrameRate(fps, FIXED_SOURCE)`, dùng cả vùng tai thỏ/đục lỗ. PC chụp & mã hoá đúng bằng số Hz đó.
* **Độ phân giải tối đa**: màn hình ảo trên PC được đặt **đúng bằng độ phân giải gốc của thiết bị** → hiển thị 1:1, không co giãn.

### Số đo thực tế
PC: RTX 3050 Laptop, màn 2560×1440 @ 144 Hz → Lenovo TB373FU (Dimensity 8300, 2944×1840 @ 144 Hz, Android 15), cáp USB, HEVC NVENC:

| Chỉ số | Nhân bản 2560×1440 | Màn hình rời 2944×1840 @ 144 Hz (VDD) |
|---|---|---|
| Khung hình gửi / hiển thị | ~150–160 fps | ~90 fps (giới hạn bởi nguồn hình động dùng để thử) |
| Giải mã trên tablet (`c2.mtk.hevc.decoder.lowlatency`) | ~8–9 ms | ~12–13 ms |
| RTT PC ↔ tablet qua USB | 1–2 ms | 1–10 ms |
| Bitrate | ~30 Mbps | ~29 Mbps |

Ở 2944×1840, nếu để frame vượt quá ~170 fps (con trỏ chuột cập nhật 1000 Hz) decoder bị dồn (giải mã ~50 ms) – vì vậy app chặn trần bằng `select` ngay sau `ddagrab` (bỏ frame đến sớm hơn 0,85 chu kỳ, không giữ frame nên không thêm trễ).

## Cài đặt

### 1. Trên PC
1. Cài **.NET Desktop Runtime 8 trở lên** (máy bạn đã có .NET 9).
2. Cài **Virtual Display Driver** (bắt buộc – để có màn hình mở rộng thật): lần đầu mở app, nếu máy chưa có màn hình ảo thì app chỉ hiện màn hình **Cài màn hình ảo để bắt đầu** với hướng dẫn từng bước và nút **Cài driver màn hình ảo** (Windows hỏi quyền admin → bấm Yes; có thể hỏi tin cậy nhà phát hành → bấm Install). Cài xong (Windows tạo được màn hình ảo) app mới mở giao diện chính. Nếu driver đã cài nhưng không chạy (bị tắt / lỗi trong Device Manager), màn hình này đổi thành **Sửa driver màn hình ảo** (cài lại + tắt/bật lại thiết bị) và ghi rõ trạng thái thiết bị.  
   App cài trực tiếp từ gói driver đã ký số (SignPath Foundation) trong thư mục `vdd` cạnh `UsbDisplay.exe` (đi kèm sẵn trong file zip ở trang Releases) – tải từ <https://github.com/VirtualDrivers/Virtual-Display-Driver/releases> (`Signed-Driver-v24.12.24-x64.zip`) – bằng SetupAPI (tạo thiết bị `Root\MttVDD`, giống `devcon`). Trình cài `setup.exe` của dự án **không** được ký số nên app không dùng.  
   Sau khi cài sẽ có `C:\VirtualDisplayDriver\vdd_settings.xml` và màn hình mới **"VDD by MTT"** trong *Settings → Display* (chế độ Extend). Kéo nó tới vị trí mong muốn so với màn hình thật.  
   Gỡ: *Device Manager → Display adapters → Virtual Display Driver → Uninstall device*.  
   *Mặc định app luôn xuất ra màn hình ảo (chế độ mở rộng). Vẫn có thể chọn nhân bản một màn hình thật trong Cài đặt → Màn hình.*
3. Đặt **ffmpeg.exe** (bản Windows ≥ 6.1, ví dụ <https://www.gyan.dev/ffmpeg/builds/> "essentials" hoặc "full") vào cùng thư mục với `UsbDisplay.exe`.
4. `platform-tools\adb.exe` đã đi kèm trong `dist\`.

### 2. Trên Android
1. Bật **Tuỳ chọn nhà phát triển** → **Gỡ lỗi USB** (USB debugging).
2. Cắm cáp, bấm **Cho phép** khi điện thoại hỏi khoá RSA.
3. App PC tự cài `UsbDisplay.apk` nếu chưa có (hoặc bấm *Cài app Android*).
4. Samsung/Xiaomi…: nếu muốn 120/144 Hz, đặt *Độ mượt chuyển động* = **Thích ứng / Cao** trong cài đặt màn hình của máy.

### 3. Sử dụng
1. Mở `UsbDisplay.exe` rồi cắm máy tính bảng – app **tự nhận thiết bị** (không cần bấm làm mới) và cho biết cần làm gì tiếp (ví dụ “Bấm Cho phép trên máy tính bảng”).
2. Bấm nút lớn **Bắt đầu**. Muốn khỏi bấm: bật **Tự động bắt đầu khi cắm máy tính bảng** (bấm Dừng thì app không tự bật lại cho tới khi cắm lại cáp).
3. Nếu thiếu thứ gì, thẻ **Cần chuẩn bị** trên trang chính hiện ra kèm nút xử lý ngay: cài màn hình ảo, hoặc **Thêm độ phân giải** đúng `WxH @ Hz` của thiết bị (cần quyền admin, app sửa `vdd_settings.xml` và khởi động lại driver).
4. Khi đang chạy, các ô **Hiệu năng** cho biết fps thực tế trên máy tính bảng, độ trễ USB, băng thông và độ trễ âm thanh (xanh = tốt, vàng = cần chú ý).

Giao diện gồm 3 trang ở thanh bên: **Trang chính** (trạng thái, nút Bắt đầu/Dừng, âm thanh, cảm ứng, hướng xoay), **Cài đặt** (màn hình, chất lượng hình, kết nối, chủ đề Sáng/Tối/Tự động theo Windows) và **Nhật ký** (chi tiết kỹ thuật, có nút Sao chép). Mọi thay đổi được lưu ngay.

Tuỳ chọn:
* **Codec**: Tự động chọn HEVC nếu cả GPU và điện thoại đều hỗ trợ phần cứng (chất lượng tốt hơn ~30–40% cùng bitrate), ngược lại H.264.
* **Bitrate**: 0 = tự động theo số điểm ảnh × fps (8–120 Mbps). USB 2.0 qua adb thường chịu được ~150–250 Mbps, USB 3 cao hơn.
* **Nhập liệu**: cảm ứng đa điểm (Windows Synthetic Pointer API, tối đa 10 ngón – `InjectTouchInput` cũ bị Windows từ chối (lỗi 87) trên màn hình ảo IddCx nên app không dùng; nếu inject vẫn lỗi app tự chuyển sang giả lập chuột), giả lập chuột, hoặc tắt. Chuột/bàn di cắm vào máy tính bảng cũng được chuyển về PC (di chuyển, click trái/phải/giữa, cuộn).
* **Dọc (portrait)**: dùng máy tính bảng xoay dọc.
* **Âm thanh** (đổi được khi đang chạy, nút **🔔 Phát âm thử** để kiểm tra):
  * **Loa riêng: <thiết bị phát>** – tablet thành **một đầu ra âm thanh riêng** của Windows: app thu đúng thiết bị đó, bạn chọn nó trong *Sound output* (hoặc trong từng app / *Volume mixer*) thì tiếng chỉ ra loa tablet. Nên dùng một **loa ảo** (không có loa thật phía sau): app tự gợi ý *Steam Streaming Speakers* (có sẵn khi cài Steam) hoặc *CABLE Input* của [VB-Audio Virtual Cable](https://vb-audio.com/Cable/) (miễn phí, đã được Microsoft ký). Cũng có thể dùng một thiết bị thật **không gắn loa**, ví dụ âm thanh HDMI/DisplayPort của màn hình (*LED MONITOR (NVIDIA High Definition Audio)*) khi không cắm loa vào jack 3.5 của màn hình – lưu ý khi màn hình tắt/ngủ thì thiết bị này biến mất (app tự nối lại khi nó xuất hiện, nhưng Windows có thể chuyển âm thanh sang loa khác).
  * **Nhân bản loa mặc định** – tablet phát lại đúng âm thanh đang ra loa PC.
  * Thu bằng **WASAPI loopback**, gửi PCM 16-bit stereo không nén (~1,5 Mbps – không tốn thời gian nén/giải nén); card âm thanh 96/192/384 kHz được hạ về 48 kHz. Tablet phát bằng `AudioTrack` *low-latency*, bộ đệm tự điều chỉnh (~15–30 ms, tự cắt phần trễ dồn). Phím âm lượng của tablet chỉnh âm lượng âm thanh từ PC.
  * *Vì sao không tạo hẳn thiết bị tên "USB Display"?* Cần một driver âm thanh kernel; khi bật **Secure Boot**, Windows chỉ nạp driver loại này nếu được **Microsoft** ký (driver mã nguồn mở *Virtual Audio Driver* chỉ có chữ ký SignPath → lỗi *Code 52*). Driver màn hình ảo thì là user-mode nên không bị giới hạn này.
* **Hiện thống kê trên thiết bị**: fps, Mbps, thời gian giải mã ngay trên màn hình điện thoại.
* **Khi ngắt kết nối: tắt màn hình ảo, đưa cửa sổ về màn hình chính** (mặc định bật): phiên kết thúc vì bất kỳ lý do gì – bấm Dừng, đóng app PC, app trên tablet bị đóng, rút cáp, hoặc thiết bị không phản hồi quá 8 s – thì app **tháo màn hình ảo khỏi desktop** (như *Disconnect this display* trong Cài đặt). Windows tự dời mọi cửa sổ trên đó về màn hình chính và chuột không còn lạc sang vùng không ai thấy. Lần **Bắt đầu** sau, màn hình ảo được gắn lại đúng vị trí + độ phân giải cũ (lưu ở `%AppData%\UsbDisplay\virtual-display.json`). Nếu app PC bị tắt ngang (crash, End task) thì lần mở app sau sẽ tháo màn hình ảo.

Chụp thử giao diện (dành cho phát triển): `UsbDisplay.exe --uishot out.png <home|settings|log> <light|dark> [live|screen|menu|session]`.

## Build từ mã nguồn

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```
Kết quả nằm trong `dist\`. Script dùng .NET SDK/JDK/Android SDK của máy, hoặc tự lấy từ Unity Editor (module Android) nếu có. Lần đầu `gradlew` sẽ tải Gradle 9.1.

* PC: `pc\` – `dotnet publish pc\UsbDisplay.csproj -c Release`
* Android: `android\` – `gradlew assembleRelease` (AGP 9.0, compileSdk 36, minSdk 24)

Logo: nguồn vector `assets\logo.svg`. Sinh lại icon: `assets\make-pc-icon.ps1` (→ `pc\app.ico`, render bằng Edge headless) và `assets\make-android-icons.ps1` (→ adaptive icon `res\mipmap-anydpi-v26`, VectorDrawable).

Công cụ chẩn đoán:
```powershell
UsbDisplay.exe --selftest | more                              # liệt kê màn hình/GPU, lệnh ffmpeg sẽ dùng
UsbDisplay.exe --encodetest 0 hevc 5 test.hevc | more         # thử chụp màn hình #0 + mã hoá 5 giây
```

## Giao thức (tóm tắt)
Mỗi gói: `[u8 type][u32 len][payload]`, big-endian, một socket song công.

| Hướng | type | payload |
|---|---|---|
| PC→TB | 1 JSON | `{"type":"config","codec","width","height","fps","showStats"}` |
| PC→TB | 2 VIDEO | `[i64 ptsUs][u8 flags: 1=key,2=config][Annex-B]` |
| PC→TB | 3 PING | `[i64 t]` |
| PC→TB | 4 AUDIO | PCM s16le stereo (tần số theo JSON `{"type":"audio","enabled","rate","channels"}`) |
| TB→PC | 1 JSON | `hello` (độ phân giải, Hz, các mode, khả năng decoder) / `stats` / `restart` |
| TB→PC | 2 TOUCH | `[action][actionId][n] n×([id][f32 x][f32 y][f32 pressure])` (x,y ∈ 0..1) |
| TB→PC | 3 PONG | như PING |
| TB→PC | 4 MOUSE | `[kind][f32 x][f32 y][i32 buttons][f32 vscroll][f32 hscroll]` |

## Hạn chế đã biết
* Cần Virtual Display Driver (bên thứ ba, mã nguồn mở, đã ký số) để có màn hình **mở rộng**; tự viết driver IddCx đòi hỏi chứng chỉ ký driver của Microsoft.
* Khi app Android bị ẩn rồi mở lại, PC khởi động lại encoder để có keyframe mới (~0,3–0,5 s).
* Windows thỉnh thoảng thu hồi Desktop Duplication (DXGI_ERROR_ACCESS_LOST, vd. khi đổi chế độ màn hình, UAC, game toàn màn hình): app tự khởi động lại ffmpeg sau ~150 ms, tablet giữ nguyên decoder nên hình chỉ khựng rất ngắn.
* H.264 bị giới hạn ~4096 px chiều rộng; màn hình lớn hơn hãy dùng HEVC.

## Micro của máy tính bảng (đầu vào âm thanh cho PC)

1. Cài micro ảo **VB-CABLE** (miễn phí, https://vb-audio.com/Cable/ – chạy `VBCABLE_Setup_x64.exe` bằng quyền quản trị).
   Bộ cài thường tự đặt "CABLE Input" làm **loa** mặc định. Khi đó app sẽ cảnh báo: hãy chọn lại loa/tai nghe thật trong Cài đặt âm thanh của Windows.
2. Trên trang chính, bật công tắc **Micro của máy tính bảng**, chọn "Micro ảo: CABLE Output" và kiểu thu:
   - **Giọng nói** (lọc ồn, khử vọng) – nên dùng khi gọi điện hoặc họp.
   - **Âm thanh gốc**.
3. Trong Zoom, Meet, Discord, OBS… chọn micro **CABLE Output (VB-Audio Virtual Cable)**, hoặc bấm **Đặt làm micro mặc định**.

Quyền ghi âm trên tablet được cấp tự động qua USB. Tablet hiện nhãn "● Micro đang bật" khi micro đang được dùng.
Danh sách kiểm thử: `docs/testcases-mic.md`.

## Chiếu điện thoại lên PC (kèm âm thanh, ghi bằng OBS)

Chiều ngược lại: xem màn hình điện thoại / máy tính bảng Android trong một cửa sổ trên PC.

1. Trong app PC chọn **Chiếu điện thoại** → **Bắt đầu chiếu**.
2. **Android 12 trở lên: không cần bấm gì trên điện thoại** – app quay màn hình bằng quyền shell của adb (cách của scrcpy), nên thấy đủ bàn phím, thanh trạng thái và không có hộp thoại xin phép. Android 10–11: bấm **Bắt đầu / Start now** trên điện thoại (hoặc bật **Không hỏi lại trên điện thoại**); khi chia sẻ màn hình kiểu này một số máy (vd. vivo) tự che bàn phím và thanh trạng thái.
3. Cửa sổ "USB Display – <tên máy>" hiện ra đúng tỉ lệ màn hình điện thoại; F11 / nhấp đúp để toàn màn hình, Esc để thoát. Xoay điện thoại thì cửa sổ tự đổi chiều.

```
 Android                                                        Windows
 màn hình ảo (quyền shell) ─▶ MediaCodec HW (H.264/HEVC,  ─┐
                    (khung mới mỗi lần màn hình vẽ, tới 120/144 Hz)│ adb forward tcp:27184
 đầu ra âm thanh (REMOTE_SUBMIX) ─▶ PCM 48 kHz stereo (10 ms/gói, không nén) ─┤ localabstract:usbdisplay_shell
                                                                   ▼
            Media Foundation (DXVA, MF_LOW_LATENCY) ─▶ texture NV12 ─▶ D3D11 Video Processor ─▶ swap chain lật
            WASAPI (đệm ~40 ms) ─▶ loa mặc định hoặc thiết bị tuỳ chọn (vd. CABLE Input)
```

* **Đủ khung hình**: điện thoại mã hoá theo tần số quét thật (vd. 120 Hz), không B-frame, ưu tiên thời gian thực; màn hình đứng yên thì lặp lại khung mỗi 100 ms.
* **Trễ thấp**: giải mã + hiển thị hoàn toàn trên GPU, mỗi khung trình chiếu ngay (Present không chờ vsync). App đo độ trễ từ lúc điện thoại dựng khung tới lúc PC trình chiếu (đồng bộ đồng hồ qua ping/pong) và hiện ở ô **Độ trễ**.
* **Độ phân giải "Tự động" (mặc định)**: gửi vừa đúng số điểm ảnh màn PC lớn nhất hiển thị được (vd. màn 2560×1440: điện thoại dựng đứng 648×1440, xoay ngang 2560×1152), rồi lùi thêm nếu bộ mã hoá của điện thoại không kịp fps (PerformancePoint, Android 10+). Bitrate tự động ≈ 0,18 bit/điểm ảnh (tối đa 100 Mbps – qua USB dư băng thông).
* **Số đo** (cuộn liên tục): vivo V2453A (Snapdragon, 120 Hz) – Tự động ≈ 115 fps, trễ ≈ 22 ms; Gốc 1256×2800 ≈ 115 fps, ≈ 30 ms. Lenovo Tab (MediaTek, 144 Hz) – 1920 px ≈ 126 fps, ≈ 17 ms; Gốc 2944×1840 ≈ 48 fps, ≈ 46 ms (bộ mã hoá quá tải). Màn hình đứng yên thì điện thoại gửi ít hoặc không gửi khung (PC giữ khung cuối).
* Chỉ một cửa sổ PC chiếu một điện thoại tại một thời điểm; cửa sổ thứ hai sẽ chờ tới khi cửa sổ đầu đóng.
* **Điều khiển bằng chuột & bàn phím** (bật/tắt trong trang *Chiếu điện thoại* hoặc phím **F9** trong cửa sổ): chuột trái = chạm/vuốt, chuột phải = Quay lại, chuột giữa = Màn hình chính, lăn chuột = cuộn; gõ phím trực tiếp (tiếng Việt/emoji đi qua clipboard của điện thoại), Ctrl+V dán chữ từ PC, Ctrl+A/C/X/Z như trên điện thoại. Chạy bằng quyền shell của adb (như scrcpy) – không cần bật Trợ năng trên điện thoại.
* **OBS**: nguồn *Window Capture* → cửa sổ `USB Display – …`, phương pháp *Windows 10 (1903 trở lên)*; âm thanh: *Application Audio Capture* → `UsbDisplay.exe` (hoặc *Desktop Audio*).
* **Âm thanh**: Android 12+ thu toàn bộ đầu ra âm thanh (kiểu scrcpy) – trong lúc chiếu điện thoại có thể không phát tiếng ra loa của nó. Android 10–11: thu qua chia sẻ màn hình (trừ âm thanh cuộc gọi và ứng dụng chặn ghi âm), điện thoại vẫn phát tiếng.
* H.265 cần gói *HEVC Video Extensions* trên Windows; mặc định dùng H.264.
* Mất kết nối giữa chừng (rút cáp, adb khởi động lại): điện thoại giữ quyền 30 giây, PC tự nối lại không cần bấm lại.

Kiểm thử không giao diện: `UsbDisplay.exe --mirrortest <serial> <giây> [codec=h264] [max=-1 (tự động; 0 = gốc)] [fps=0] [mbps=0] [audio=1] [shot=file.png]` (in số đo mỗi giây).

## Tác giả & ủng hộ

USB Display do **Đặng Quang Hậu** ([@HauTyrant](https://github.com/HauTyrant)) phát triển và phát hành miễn phí. Nếu app giúp ích cho bạn, bạn có thể mời mình một ly cà phê ☕ – mọi khoản ủng hộ đều giúp app tiếp tục được cập nhật. Cảm ơn bạn!

<p align="center"><img src="assets/donate-qr.jpg" alt="Mã QR nhận tiền – DANG QUANG HAU" width="280"><br><sub>Quét bằng app ngân hàng, MoMo hoặc ZaloPay (cũng có trong app: nút <b>Ủng hộ tác giả</b> ở thanh bên)</sub></p>

## Giấy phép

Mã nguồn phát hành theo giấy phép [MIT](LICENSE).

Các thành phần bên thứ ba **không** nằm trong repo, mỗi thành phần theo giấy phép riêng: [ffmpeg](https://ffmpeg.org/legal.html), [Android platform-tools (adb)](https://developer.android.com/tools/releases/platform-tools), [Virtual Display Driver](https://github.com/VirtualDrivers/Virtual-Display-Driver), [VB-CABLE](https://vb-audio.com/Cable/) (tuỳ chọn, cho micro).
