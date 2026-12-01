# Baseline Verification — T001

**Ngày:** 2026-11-27

**Source:** `47de5d1` (`master` tại lúc tạo worktree), chưa có production change của feature.

**Worktree:** `feat/keeper-generational-update`

## 1. `dotnet test` orchestration — lỗi trước test cases

Command đã chạy lại isolated:

```powershell
dotnet test "router balancing test/router balancing test.csproj" --nologo
```

Kết quả: **exit 1**, không có test count vì runner dừng trước khi execute tests.

```text
System.InvalidOperationException: A new handshake '(net10.0, x64, 39e31f686b4446218cae974ee7ed5875)'
was received for the test application that doesn't match the previous handshake
'(net10.0, x64, c0b3b95f8ecb4a10816fdb855436f88e)'.
```

Lần chạy đầu cũng dừng tương tự với một cặp handshake IDs khác. Process inspection không thấy test apphost cũ còn sót; chỉ có production `router-balancing` đang chạy. Chưa xác định vì sao `dotnet test` nhận hai handshakes, nhưng lỗi nằm ở orchestration/handshake giữa CLI và test application, không phải một assertion failure.

## 2. Direct Microsoft Testing Platform runner — baseline đạt

Command chạy cùng compiled test DLL, bỏ qua `dotnet test` orchestration:

```powershell
dotnet "router balancing test/bin/Debug/net10.0/router balancing test.dll"
```

Kết quả: **exit 0**.

```text
xUnit.net v3 Microsoft.Testing.Platform v2 Runner v4.0.2+0c7aa4991f
(64-bit .NET 10.0.15)

Test run summary: Passed!
  total: 1606
  failed: 0
  succeeded: 1606
  skipped: 0
  duration: 1m 43s 767ms
```

## Kết luận và cách dùng baseline

- Baseline production/test code: **1606 succeeded, 0 failed, 0 skipped**.
- Không áp dụng production fix hoặc test fix cho handshake mismatch.
- Trong khi CLI issue chưa được xử lý, dùng direct MTP command ở trên làm full-suite verification cho feature; command `dotnet test` vẫn được ghi nhận là đang lỗi orchestration, không được báo là pass.
- Các analyzer warnings từ lần compile baseline đầu là cảnh báo hiện có, không phải test failures.
