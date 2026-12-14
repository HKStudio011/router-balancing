# AGENTS.md — Hướng dẫn cho Agent

## Tổng quan dự án

**router-balancing** — ứng dụng **.NET MAUI Blazor Hybrid** cân bằng tải (load balancing) các request gửi tới các nhà cung cấp LLM (provider LLM: OpenAI, Anthropic, Azure OpenAI, v.v.).

Trạng thái hiện tại: scaffold MAUI Blazor Hybrid (net10.0) + thư mục test xUnit. Chi tiết thiết kế sẽ được thảo luận và bổ sung sau khi khởi tạo dự án.

### Cấu trúc

| Thành phần | Đường dẫn | Mô tả |
|---|---|---|
| Solution | `router-balancing.slnx` | File solution |
| App MAUI Blazor Hybrid | `router-balancing/` | Ứng dụng chính (Razor Components, `wwwroot/`, `Platforms/`) |
| Test project | `router balancing test/` | Unit test (xUnit) |
| Platform-specific | `router-balancing/Platforms/` | Android, iOS, MacCatalyst, Windows |

### Stack

- .NET 10 / .NET MAUI (`UseMaui=true`, `SingleProject`)
- Blazor Hybrid: `Microsoft.AspNetCore.Components.WebView.Maui`
- XAML Source Generation (`MauiXamlInflator=SourceGen`)
- Test: xUnit
- `Nullable=enable`, `ImplicitUsings=enable` — **bắt buộc giữ nguyên**

### Lệnh thường dùng

```bash
dotnet build router-balancing.slnx          # build toàn solution
dotnet build router-balancing/router-balancing.csproj -f net10.0-windows10.0.19041.0   # build app trên Windows
dotnet test "router balancing test/router balancing test.csproj"   # chạy unit test
```

---

## CodeGraph

CodeGraph đã được cài sẵn — SQLite knowledge graph của symbols/edges/files. Khi repo có thư mục `.codegraph/` ở gốc, **ưu tiên dùng CodeGraph thay cho grep/find/đọc file rải rác** khi cần hiểu hoặc định vị mã nguồn; nếu không có index, bỏ qua CodeGraph.

### Cách dùng

- **MCP tool (khuyến nghị):** `codegraph_explore` — một lệnh gọi trả về source verbatim (kèm số dòng) của các symbol liên quan + đường gọi (call path) giữa chúng, kể cả dynamic dispatch mà grep không theo được. Truyền `projectPath` = đường dẫn gốc repo (`D:\Code\router-balancing`).
  - Ví dụ câu hỏi: `"BalancerMiddleware Invoke"` hoặc `"provider selection strategy"` hoặc `"MauiProgram cách đăng ký services"`.
- **Shell (luôn chạy được):**
  ```bash
  codegraph explore "<symbol names or câu hỏi>"   # in cùng output ra terminal
  ```

### Nếu chưa có index

- Kiểm tra: `Test-Path .codegraph`
- Nếu chưa có, báo người dùng rằng họ có thể chạy `codegraph init` để bật CodeGraph cho repo này (**không tự chạy init** — việc index là quyết định của người dùng).
- Khi chưa có index, quay lại công cụ mặc định: `glob` (tìm file), `grep` (tìm nội dung), `read` (đọc file).

---

## Bản đồ công cụ & workflow

### Công cụ đã cài sẵn

| Công cụ | Vị trí cài đặt | Vai trò |
|---|---|---|
| **Superpowers** | Plugin của OpenCode | Điều phối brainstorming, thiết kế, TDD, triển khai, delegation, review và verification. Bắt đầu bằng `using-superpowers`, rồi dùng process skill phù hợp trước implementation skill. |
| **Spec Kit (`speckit`)** | Các command `/speckit.*` của OpenCode | Quản lý requirements, spec, technical plan, tasks và acceptance criteria; là **nguồn sự thật duy nhất cho các artifact này**. `analyze` kiểm tra consistency, `converge` đối chiếu và hoàn thiện sau implementation. |
| **CodeGraph** | Đã cài sẵn | Khảo sát symbols, dependencies, call paths và blast radius khi repo có `.codegraph/`; xem section CodeGraph ở trên. Không tự `codegraph init`. |
| **OCR Delegate** | Đã cài sẵn | Hỗ trợ host-agent điều phối independent review: `ocr delegate preview` lấy file/mode/ref metadata, `ocr delegate rule` lấy resolved rules. Không gọi LLM qua OCR ở chế độ này. |
| **`security-audit`** | Skill đã cài sẵn | Đánh giá bảo mật với phạm vi và mức độ phù hợp yêu cầu; findings phải có evidence và severity. |
| **`frontend-design`** | Skill đã cài sẵn | Định hướng aesthetic, typography và lựa chọn UI có chủ đích khi tạo hoặc reshape giao diện. |
| **Visual Companion** | Thuộc `brainstorming` của Superpowers | Trình bày mockup/diagram/prototype bằng browser khi hình ảnh hữu ích hơn text; chỉ đề xuất just-in-time và dùng sau khi người dùng chấp nhận. |
| **Matt Pocock Skills** | Bộ skill đã cài sẵn | Bổ trợ kỹ thuật chuyên biệt như `grilling`, `domain-modeling`, `codebase-design`, `diagnosing-bugs`, `code-review` và các skill phù hợp khác. |
| **Ponytail** | Đã cài sẵn | Ưu tiên thay đổi nhỏ nhất đáp ứng đầy đủ yêu cầu, tái sử dụng code hiện có và hạn chế abstraction, dependency hoặc tính năng không cần thiết. |

Chỉ dùng công cụ khi phù hợp ngữ cảnh, không phải vì công cụ có sẵn. Khi cần flags chi tiết, đọc `--help` hoặc tài liệu chính thức thay vì đoán.

## Agent Workflow

Sử dụng **Spec Kit và Superpowers như một quy trình thống nhất**, kết hợp **Matt Pocock Skills và Ponytail** làm công cụ bổ trợ:

- **Spec Kit** quản lý requirements, spec, technical plan, tasks và acceptance criteria, đồng thời là nguồn sự thật duy nhất cho các artifact này.
- **Superpowers** phụ trách brainstorming, thiết kế, TDD, triển khai, delegation, review và verification dựa trên artifact của Spec Kit.
- **Matt Pocock Skills** bổ trợ kỹ thuật chuyên biệt: `grilling` làm rõ yêu cầu, `domain-modeling` và `codebase-design` hỗ trợ thiết kế, `diagnosing-bugs` chẩn đoán lỗi, `code-review` đánh giá chất lượng code và các skill khác khi phù hợp.
- **Ponytail** áp dụng xuyên suốt thiết kế, triển khai và review để ưu tiên tái sử dụng và giải pháp đơn giản. Không đánh đổi tính đúng đắn, bảo mật, xử lý lỗi, kiểm thử hoặc khả năng bảo trì để giảm số dòng code.
- Kết quả brainstorming là đầu vào cho `specify`; không giữ design doc song song làm nguồn sự thật trừ khi người dùng yêu cầu. Không tạo spec, plan hoặc task list trùng lặp; `writing-plans` chỉ dùng cho workflow ngoài Spec Kit khi được yêu cầu.
- `/speckit.implement` là entry point đọc và điều phối tasks; các skill Superpowers phù hợp thực hiện TDD/execution và verification trong bước triển khai. Nếu phạm vi hoặc thiết kế thay đổi, cập nhật artifact của Spec Kit trước khi tiếp tục.

**Luồng đầy đủ, được rút gọn theo nguyên tắc 8 và 11:**

**CodeGraph khảo sát → Superpowers brainstorming + Matt Pocock `grilling` khi cần → Spec Kit lập spec/plan/tasks + `domain-modeling`/`codebase-design` khi cần → Superpowers triển khai + Ponytail + TDD → test + review phù hợp (`code-review`, `ponytail-review`, OCR Delegate) + `security-audit` theo rủi ro → Spec Kit convergence.**

**Nguyên tắc thực thi:**

1. **CodeGraph:** Khi có index, khảo sát codebase, dependencies, kiến trúc hiện tại và blast radius trước khi thay đổi. Tận dụng kết quả trong brainstorming, planning và review.
2. **Brainstorming và Grilling:** Superpowers điều phối làm rõ yêu cầu và thiết kế. Dùng `grilling` khi yêu cầu mơ hồ, thiếu ràng buộc hoặc còn quyết định quan trọng chưa chốt; không hỏi lại những gì đã rõ.
3. **Specification và Planning:** Spec Kit quản lý toàn bộ spec, technical plan, tasks và acceptance criteria. `domain-modeling` và `codebase-design` chỉ bổ trợ phân tích, không tạo tài liệu hoặc kế hoạch song song. Luồng artifact mặc định: `/speckit.specify` → `/speckit.clarify` khi cần → `/speckit.plan` → `/speckit.tasks` → `/speckit.analyze`.
4. **Implementation:** Superpowers điều phối triển khai, delegation và TDD. Ponytail định hướng giải pháp đơn giản nhất đáp ứng spec; ưu tiên sửa và tái sử dụng code hiện có trước khi tạo abstraction, module hoặc dependency mới.
5. **Testing và Debugging:** Áp dụng TDD cho logic phù hợp, test RED trước production change và thêm regression test khi sửa lỗi. Dùng `systematic-debugging` trước khi sửa bug/test failure/regression; dùng `diagnosing-bugs` cho lỗi phức tạp hoặc chưa rõ nguyên nhân trong cùng luồng chẩn đoán. Không thay xác minh thực tế bằng suy đoán.
6. **Review và Security:** Chọn Superpowers review, Matt Pocock `code-review` và `ponytail-review` theo nhiệm vụ, không chạy trùng cùng một review seat. Dùng OCR Delegate cho independent review và `security-audit` cho thay đổi nhạy cảm về bảo mật. Tổng hợp findings và loại bỏ trùng lặp.
7. **Frontend và Visual Verification:** Dùng `frontend-design` và Visual Companion theo mức độ khi thiết kế, triển khai hoặc đánh giá giao diện. Xác minh trực quan khi phù hợp; Visual Companion chỉ dùng sau khi người dùng chấp nhận.
8. **Điều phối Skills:** Chỉ kích hoạt skill phù hợp. Không chạy nhiều workflow cùng chức năng hoặc tạo vòng lặp planning/review không cần thiết; Superpowers giữ vai trò điều phối chính.
9. **Phạm vi thay đổi:** Không tự mở rộng yêu cầu, refactor ngoài phạm vi hoặc thêm dependency không cần thiết. Nếu cần thay đổi ngoài spec, cập nhật Spec Kit và xác nhận các quyết định ảnh hưởng đáng kể trước khi triển khai.
10. **Thứ tự ưu tiên:** Spec Kit quyết định requirements và acceptance criteria; Superpowers điều phối quy trình; Matt Pocock cung cấp kỹ thuật chuyên biệt; Ponytail kiểm soát tính đơn giản. Khi có xung đột, ưu tiên yêu cầu trực tiếp của người dùng, tính đúng đắn, bảo mật và khả năng kiểm chứng.
11. **Quy trình linh hoạt:** Với nhiệm vụ nhỏ, rõ ràng và ít rủi ro, rút gọn brainstorming, grilling, planning và review không cần thiết; vẫn kiểm thử hoặc xác minh kết quả phù hợp.
12. **Convergence:** Chỉ đánh dấu hoàn thành khi implementation đáp ứng spec, acceptance criteria và đã được kiểm thử hoặc xác minh. Dùng `/speckit.converge` để đối chiếu, cập nhật trạng thái tasks và báo cáo rõ phần chưa kiểm chứng hoặc rủi ro còn lại.
13. **Git:** Có thể tạo branch nhưng **không tạo worktree trừ khi được yêu cầu**. Quy tắc áp dụng cho cả agent chính và subagent.

### Quy tắc sử dụng công cụ bổ trợ

- **Review trực tiếp bằng OCR LLM:** dùng `ocr_review` cho workspace/commit/range; dùng `preview` khi cần chốt scope trước. Dùng `ocr_health` khi nghi vấn cấu hình/kết nối OCR.
- **OCR Delegate:** không dùng trùng với `ocr_review` cho cùng một review seat; host-agent tự thực hiện review bằng metadata/rules do delegate trả về.
- **Security:** full `security-audit` workflow chỉ khi explicit audit/pentest/full review/report; thay đổi nhạy cảm về bảo mật dùng focused review, không tự biến bugfix thường thành pentest.
- **UI:** `frontend-design` không bắt buộc cho mọi CSS/bug nhỏ. Visual Companion không dùng cho quyết định thuần kỹ thuật hoặc requirements còn mơ hồ; làm rõ requirements/tradeoffs bằng text trước và không tự mở browser khi chưa có chấp thuận.
- **Spec Kit `checklist`:** kiểm tra chất lượng/completeness của requirements, **không phải test implementation**.
- **Spec Kit `constitution`:** chỉ tạo/cập nhật project constitution; `github.taskstoissues` chuyển tasks thành issues.
- **Spec Kit `analyze`:** non-destructive consistency analysis giữa spec/plan/tasks, không thay thế code review.

---

## Quy chuẩn chất lượng code

### Nguyên tắc chung

1. **Compile & test phải xanh:** sau mỗi thay đổi chạy `dotnet build` (và `dotnet test` nếu sửa logic/đơn vị test liên quan). Không báo hoàn thành khi chưa xác minh bằng lệnh.
2. **Nullable reference types bật:** mọi tham chiếu có thể null phải được xử lý tường minh (`?`, `!` chỉ khi chắc chắn, `is null`/`ArgumentNullException.ThrowIfNull` khi cần).
3. **Không để lại code rác:** không debug print, không code comment-out, không TODO vô chủ (TODO phải kèm tên người/nhóm).
4. **Tên đặt có ý nghĩa:** `PascalCase` cho type/method/property; `camelCase` cho biến local/parameter; `snake_case` cho file Razor CSS scope nếu theo template. Tránh tên như `data2`, `temp`, `handler`.
5. **Mỗi unit một trách nhiệm:** hàm ngắn, dễ test; tách interface khi cần mock (`IHttpClientFactory`, strategy, handler...).
6. **Xử lý lỗi chủ động:** không nuốt exception (`catch {} rỗng` cấm); dùng `ILogger` để ghi log lỗi; phân biệt lỗi retry được (5xx, timeout) vs không retry được (4xx) — đặc biệt quan trọng với project load-balancing LLM.
7. **Bảo mật:** không commit API key/secret; key chỉ qua configuration/người dùng; không ghi log nội dung request chứa secret.
8. **Test:** logic cân bằng tải (chọn provider, health check, failover, retry, weighting) **phải có unit test**. Test name mô tả hành vi: `SelectProvider_WhenPrimaryFails_FailoverToSecondary`.
9. **Commit nhỏ, một việc một commit**; message tiếng Anh, concise, theo conventional commit (`feat:`, `fix:`, `test:`, `docs:`, `refactor:`).

### Quy chuẩn comment theo ngôn ngữ

Comment phải **mô tả "tại sao" (why), không lặp lại "cái gì" (what)** code đã nói rõ. Ưu tiên đặt tên biến/hàm tốt thay vì comment. Comment **bắt buộc** trong các trường hợp: ràng buộc kinh doanh/lý do kỹ thuật không đoán được từ code, workaround/bug workaround, thuật toán phức tạp, cảnh bảo an toàn.

#### C# (.NET / MAUI)

Theo chuẩn XML Documentation Comment cho public API; comment nội bộ dùng `//`.

```csharp
/// <summary>
/// Chọn provider có trọng số cao nhất còn sống để gửi request.
/// </summary>
/// <param name="candidates">Danh sách provider đã qua health check.</param>
/// <returns>Provider được chọn; <see langword="null"/> nếu không còn provider khả dụng.</returns>
/// <exception cref="InvalidOperationException">Khi <paramref name="candidates"/> rỗng.</exception>
public LlmProvider SelectProvider(IReadOnlyList<LlmProvider> candidates)
{
    // Throttling-aware: chỉ tính trọng số khi provider đã phục hồi đầy đủ
    // (xem ADR-003) — tránh dồn traffic khi latency còn cao.
    var healthy = candidates.Where(p => p.IsHealthy).ToList();
    ...
}
```

- XML doc (`///`) **bắt buộc** với: public/protected type, method, property có ý nghĩa API.
- `//` cho giải thích bên trong hàm; **không** dùng `/* */` block cho C#.
- Không comment code đã comment-out.
- Giữ comment cập nhật khi sửa code — comment sai còn tệ hơn không comment.

#### Razor / Razor Components (`.razor`)

```razor
@* Chỉ comment HTML/Razor khi markup không tự mô tả được mục đích *@
<div class="provider-list">
    @* Lặp bằng Key để tránh re-render toàn bộ list khi đổi provider *@
    @foreach (var p in Providers)
    {
        <ProviderCard @key="p.Id" Provider="p" />
    }
</div>

@code {
    /// <summary>
    /// Danh sách provider đang hoạt động, tải mỗi 30 giây.
    /// </summary>
    private List<LlmProvider> Providers { get; set; } = [];
}
```

- Comment Razor/HTML: `@* ... *@`; C# bên trong `@code`/`@functions`: theo chuẩn C#.
- Dùng XML doc cho `[Parameter]` public properties.

#### XAML (`.xaml`)

```xml
<!-- FontSize 14: theo design token Body/Medium, đừng chỉnh trực tiếp — đổi trong Styles -->
<Label FontSize="14" Text="{Binding ProviderName}" />
```

- Dùng `<!-- -->`; thường chỉ cần khi giải thích magic value/design token.

#### CSS (`.razor.css`, `app.css`)

```css
/* Z-index 100: phải nằm trên navigation drawer (z-index 50) — see MainLayout.razor */
.provider-badge { z-index: 100; }
```

- Dùng `/* */`; bắt buộc với magic number (z-index, offset, breakpoint).

#### JavaScript / TypeScript (nếu có trong `wwwroot`)

```js
// Hàm này chạy trên cả WebView cũ (Android 7) nên tránh optional chaining
function pingProvider(cfg) { ... }
```

- Dùng `//` / `/* */`; JSDoc/`/** */` cho hàm export/public.

#### Python (script tooling, nếu có)

```python
def retry_request(fn: Callable[[], T], attempts: int = 3) -> T:
    """Gọi fn tối đa `attempts` lần, backoff mũ.

    Tham số:
        fn: Hàm thực thi cần thử lại.
        attempts: Số lần thử tối đa (gồm lần đầu).
    Trả về:
        Kết quả của lần gọi thành công đầu tiên.
    Raises:
        RuntimeError: Khi hết lượt thử mà fn vẫn lỗi.
    """
```

- Docstring (""" """) cho module/class/function public; `#` cho giải thích nội bộ.
- Theo Google style docstring cho Python.

#### JSON / YAML / config

- JSON không hỗ trợ comment — giải thích bằng key mô tả hoặc file README/ADR kèm theo.
- YAML: `#` comment cho giá trị cấu hình không hiển nhiên (ví dụ timeout, endpoint).

#### Markdown tài liệu (README, tài liệu kế hoạch, ADR)

- Tiếng Việt; tiêu đề rõ ràng; code block kèm language tag; link nội bộ dùng đường dẫn tương đối.

### Quy ước tài liệu & giao tiếp

- **Tiếng Việt** là ngôn ngữ mặc định cho: giao tiếp với người dùng, kế hoạch (plan), tài liệu (README, ADR, ghi chú, comment giải thích high-level).
- **Comment code:** ngôn ngữ theo quy chuẩn từng ngôn ngữ ở trên — ưu tiên tiếng Việt cho giải thích "tại sao"; XML doc/API surface có thể dùng tiếng Anh nếu phục vụ interoperability (quyết định theo từng context, giữ nhất quán trong cùng một file).
- **Commit message / code identifier:** tiếng Anh.
- Tên biến/type: tiếng Anh (không dùng tiếng Việt có dấu trong identifier).
