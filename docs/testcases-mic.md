# Test case – Micro của máy tính bảng làm đầu vào âm thanh cho PC

## Phạm vi

Tablet thu âm bằng micro của nó và gửi PCM qua USB (cùng kết nối adb với video). PC phát luồng đó vào một
**micro ảo** (đầu phát của dây cáp âm thanh ảo, ví dụ VB-CABLE "CABLE Input"). Ứng dụng Windows (Zoom, Discord,
OBS, Ghi âm…) chọn micro tương ứng ("CABLE Output") làm đầu vào.

| Thành phần | Mô tả |
|---|---|
| Giao thức | PC → tablet JSON `{"type":"mic","enabled":true,"rate":48000,"source":"voice"\|"raw"\|"tone"}`<br>tablet → PC gói `MIC (5)` = PCM s16le mono 48 kHz (~10 ms/gói)<br>tablet → PC JSON `{"type":"mic","state":"on"\|"off"\|"denied"\|"error","message":…}` |
| Quyền | `RECORD_AUDIO`; PC cấp sẵn qua `adb shell pm grant`, nếu không được thì tablet tự hỏi người dùng |
| Nguồn thu | `voice` = VOICE_COMMUNICATION (khử vọng + lọc ồn, mặc định), `raw` = MIC, `tone` = sóng sin 1 kHz tổng hợp (chỉ dùng kiểm thử) |
| Đầu ra PC | `dev:<id thiết bị phát>` – micro ảo (tự chọn) hoặc loa bất kỳ để "nghe thử"; `off` |

Ký hiệu: **[A]** = chạy tự động bằng lệnh test, **[B]** = bán tự động (lệnh + nhìn/chụp màn hình), **[M]** = thủ công.

## Lệnh kiểm thử (sẽ thêm vào UsbDisplay.exe)

| Lệnh | Dùng để |
|---|---|
| `--miclist` | In thiết bị phát/thu và micro ảo nhận diện được |
| `--sessiontest <serial> <s> auto auto mic[=virtual\|default\|<id>] [micsrc=voice\|raw\|tone] [micwav=<file>] [mictoggle] [nogrant]` | Chạy phiên thật có micro, ghi luồng nhận được ra WAV và in thống kê `MIC …` mỗi giây |
| `--wavcheck <file> [hz]` | Phân tích WAV: tần số mẫu, độ dài, RMS/đỉnh (dBFS), tần số chủ đạo, số đoạn rớt (≥ 20 ms im lặng tuyệt đối giữa tín hiệu) |
| `--capture <captureId\|virtualmic> <s> <file>` | Thu từ một thiết bị **thu** của Windows (ví dụ CABLE Output) ra WAV – kiểm chứng ứng dụng Windows thật sự nghe được |

## Test case

### TC-01 Cấp quyền tự động [A]
- **Tiền đề:** `adb shell pm revoke com.usbdisplay android.permission.RECORD_AUDIO`
- **Bước:** `--sessiontest <serial> 8 auto auto mic=default micsrc=raw`
- **Kỳ vọng:**
  - Log có "Micro tablet: đang bật".
  - Không có hộp thoại xin quyền trên tablet.
  - `dumpsys package com.usbdisplay` cho `RECORD_AUDIO: granted=true`.

### TC-02 Thiếu quyền → tablet tự hỏi, PC báo rõ [B]
- **Tiền đề:** revoke quyền như TC-01.
- **Bước:** `--sessiontest … mic=default nogrant` (PC không tự cấp).
- **Kỳ vọng:**
  - Tablet hiện hộp thoại xin quyền micro.
  - PC log "Micro tablet: chưa có quyền – hãy bấm Cho phép trên máy tính bảng".
  - Sau khi bấm Cho phép, mic tự bật trong cùng phiên (state "on") mà không cần khởi động lại.
  - Nếu bấm Từ chối: state "denied", video vẫn chạy bình thường.

### TC-03 Toàn vẹn tín hiệu (sóng 1 kHz tổng hợp) [A]
- **Bước:**
  1. `--sessiontest … 15 … mic=default micsrc=tone micwav=t3.wav`
  2. `--wavcheck t3.wav 1000`
- **Kỳ vọng:**
  - 48000 Hz, mono.
  - Tần số chủ đạo 1000 ± 5 Hz.
  - Độ dài ≥ 90 % thời gian mic bật.
  - Số đoạn rớt = 0.
  - Đỉnh ≈ −6 dBFS (±1 dB).

### TC-04 Micro thật thu được âm thanh [A]
- **Bước:**
  1. `--sessiontest … 10 … mic=default micsrc=raw micwav=t4.wav`
  2. `--wavcheck t4.wav`
- **Kỳ vọng:**
  - RMS > −85 dBFS (không phải im lặng tuyệt đối).
  - Khoảng 100 gói/s (±10 %).
  - Không lỗi.

### TC-05 Độ trễ / bộ đệm phía PC [A]
- **Bước:** xem các dòng thống kê `MIC` trong 20 s của TC-03.
- **Kỳ vọng:**
  - Bộ đệm trung bình 20–80 ms.
  - Underrun ≤ 3 sau giây thứ 3.
  - Trim/drop ≤ 3.

### TC-06 Micro ảo: ứng dụng Windows nghe được tablet [A] (cần driver micro ảo)
- **Bước:**
  1. Phiên `mic=virtual micsrc=tone`.
  2. Đồng thời chạy `--capture virtualmic 6 t6.wav`.
  3. `--wavcheck t6.wav 1000`.
- **Kỳ vọng:** tần số chủ đạo 1000 ± 5 Hz, RMS > −30 dBFS.

### TC-07 Bật/tắt micro giữa phiên [A]
- **Bước:** `--sessiontest … 20 … mic=default micsrc=tone mictoggle`. Chế độ này tắt mic ở giây 7 và bật lại ở giây 12.
- **Kỳ vọng:**
  - Trong lúc tắt: 0 gói MIC (sau ≤ 1 s).
  - Sau khi bật lại có gói MIC trong ≤ 1,5 s.
  - FPS video trên tablet > 0 suốt phiên.
  - Không có "restart" hay mất kết nối.

### TC-08 Ngắt kết nối giải phóng micro [B]
- **Bước:**
  1. Phiên có mic.
  2. PC Stop (và lần khác: rút cáp).
  3. `adb shell dumpsys audio`, tìm mục ghi âm đang hoạt động.
- **Kỳ vọng:**
  - Không còn AudioRecord của com.usbdisplay sau ≤ 2 s.
  - Chấm "Micro" trên tablet biến mất.
  - Màn hình mất kết nối hiện như cũ.

### TC-09 Chỉ báo quyền riêng tư trên tablet [B]
- **Bước:** phiên có mic → chụp màn hình tablet.
- **Kỳ vọng:**
  - Khi mic bật có nhãn "● Micro đang bật" (đỏ) ở góc trên phải trong 3,5 s. Sau đó:
    - Android 12+: nhãn ẩn đi (hệ thống đã có chấm micro xanh).
    - Android cũ hơn: nhãn thu thành chấm đỏ nhỏ.
  - Nhãn không che nút đóng cửa sổ lâu dài.
  - Tắt mic thì nhãn biến mất ngay.

### TC-10 Mic + âm thanh PC chạy song song [A]
- **Bước:** `--sessiontest … 12 … audio mic=default micsrc=tone micwav=t10.wav`
- **Kỳ vọng:**
  - Cả thống kê audio (đệm tablet) và MIC đều có.
  - `wavcheck` đạt như TC-03.
  - Video FPS không giảm quá 10 % so với phiên không mic.

### TC-11 Không có micro ảo [B]
- **Bước:** `--miclist` trên máy chưa cài driver, rồi `--uishot … home`.
- **Kỳ vọng:**
  - `miclist` in "micro ảo: (không có)".
  - Thẻ Micro trên UI ghi rõ cần cài micro ảo, có nút "Cài micro ảo".
  - Vẫn chọn được "Nghe thử trên loa máy tính".
  - Bật mic với đích "virtual" khi không có driver → log "Chưa có micro ảo", phiên video không bị ảnh hưởng.

### TC-12 Giao diện thẻ Micro (sáng/tối) [B]
- **Bước:** `--uishot shot.png home light|dark live`.
- **Kỳ vọng:**
  - Thẻ "Micro của máy tính bảng" có công tắc, danh sách đích, chọn nguồn (Giọng nói / Âm thanh gốc), chỉ số mức âm và trạng thái.
  - Không bị cắt chữ ở cả hai chủ đề.

### TC-13 Lưu cài đặt [A]
- **Bước:** đổi công tắc, đích, nguồn → đóng app → mở lại.
- **Kỳ vọng:** giá trị giữ nguyên (`settings.json` có `MicEnabled`, `MicTarget`, `MicSource`).

### TC-14 Hồi quy – mặc định tắt mic [A]
- **Bước:** `--sessiontest … 10 auto auto` (không có `mic`).
- **Kỳ vọng:**
  - Không có gói MIC.
  - Tablet không mở AudioRecord.
  - Video, cảm ứng và âm thanh như trước (FPS ≈ 144, không lỗi).

### TC-15 Hướng dọc + mic [A]
- **Bước:** `--sessiontest … 10 auto auto portrait mic=default micsrc=tone micwav=t15.wav`
- **Kỳ vọng:** `wavcheck` đạt như TC-03 và video 1840×2944 chạy.

### TC-16 Cảnh báo loa mặc định là micro ảo [B]
- **Tiền đề:** bộ cài VB-CABLE thường tự đặt "CABLE Input" làm loa mặc định, khiến máy tính im lặng.
- **Bước:** đặt "CABLE Input" làm loa mặc định → `--uishot … home`.
- **Kỳ vọng:**
  - Mục "Cần chuẩn bị" có cảnh báo "Loa mặc định đang là CABLE Input" kèm nút "Mở cài đặt âm thanh".
  - Khi trả loa về thiết bị thật thì cảnh báo biến mất.

## Tiêu chí hoàn thành

Tất cả test [A] và [B] đều đạt. TC-06 cần cài driver micro ảo (VB-CABLE). Nếu chưa cài thì ghi "chưa chạy", không tính là đạt.

## Kết quả chạy (02-12-2026, Lenovo TB373FU / Android, Windows 11, VB-CABLE 4.5)

| TC | Kết quả | Ghi chú |
|---|---|---|
| TC-01 | ĐẠT | Sau `pm revoke`, PC tự cấp quyền → `granted=true`, mic bật, không hiện hộp thoại |
| TC-02 | ĐẠT (nhánh Cho phép) | Hộp thoại hiện trên tablet, video vẫn chạy; bấm "Trong khi dùng ứng dụng" → mic bật ngay trong phiên. Chưa chạy nhánh Từ chối |
| TC-03 | ĐẠT | 1000,0 Hz, đỉnh −6,0 dBFS, 0 đoạn rớt, 19,4/20 s |
| TC-04 | ĐẠT | Micro thật: RMS −38,6 dBFS, 100 gói/s, 0 đoạn rớt |
| TC-05 | ĐẠT | Đệm 20–30 ms ổn định, 0 underrun sau khởi động |
| TC-06 | ĐẠT | Ứng dụng thu "CABLE Output" nghe được tablet: 1000,0 Hz, −9 dBFS RMS. Lần đầu phát hiện đệm kẹt ở 110 ms → thêm cơ chế đuổi trễ; chạy lại đệm ổn định 20 ms |
| TC-07 | ĐẠT | Tắt: 0 gói, tablet dừng ghi âm (dumpsys `rec stop`); bật lại có gói sau ~0,2 s; không restart/mất kết nối |
| TC-08 | ĐẠT | Hết phiên → `rec stop` cho com.usbdisplay, chỉ báo mic tắt |
| TC-09 | ĐẠT | Nhãn hiện khi bật, ẩn sau 3,5 s (Android 12+), biến mất khi tắt |
| TC-10 | ĐẠT | Âm thanh PC + mic cùng chạy, wav đạt |
| TC-11 | ĐẠT một phần | `--miclist` trước khi cài driver: "micro ảo: (không có)". Chưa chụp UI ở trạng thái không có driver (driver đã được cài) |
| TC-12 | ĐẠT | Thẻ Micro sáng/tối hiển thị đủ, không cắt chữ (đã sửa ô "Kiểu thu" bị cắt) |
| TC-13 | ĐẠT | Cài đặt MicEnabled/MicSource/MicTarget được nạp lại đúng |
| TC-14 | ĐẠT | Không bật mic → 0 gói MIC |
| TC-15 | ĐẠT | Dọc 1840×2944 + mic: 999,9 Hz, 0 đoạn rớt |
| TC-16 | ĐẠT | Cảnh báo hiện khi loa mặc định là CABLE Input (bộ cài VB-CABLE tự đổi loa mặc định – đã trả lại LED MONITOR) |
