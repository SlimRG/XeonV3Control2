#ifndef TURBO_UNLOCK_BOOT_BADGE_H
#define TURBO_UNLOCK_BOOT_BADGE_H

typedef struct { uint8_t Blue, Green, Red, Reserved; } GOP_PIXEL;
typedef struct { uint32_t Version, HorizontalResolution, VerticalResolution; } GOP_INFO;
typedef struct { uint32_t MaxMode, Mode; GOP_INFO *Info; size_t InfoSize; } GOP_MODE;
typedef struct GOP GOP;
struct GOP {
    void *QueryMode, *SetMode;
    EFI_STATUS (EFIAPI *Blt)(GOP *, GOP_PIXEL *, uint32_t, size_t, size_t,
        size_t, size_t, size_t, size_t, size_t);
    GOP_MODE *Mode;
};

typedef enum { BadgeDisabled, BadgeGood, BadgeWarning, BadgeFailed } BADGE_STATUS;
enum { GopVideoToBltBuffer = 1, GopBltBufferToVideo = 2 };
static const EFI_GUID mGopGuid = {0x9042A9DE, 0x23DC, 0x4A38, {0x96, 0xFB, 0x7A, 0xDE, 0xD0, 0x80, 0x51, 0x6A}};

// Horizontal spans traced in a 1040 x 1160 view box. Repeated Y values
// give the S sharp horizontal cuts without a bitmap or a font dependency.
typedef struct { int16_t Y, Left, Right; } BADGE_POINT;
typedef struct { int Left, Right; } BADGE_SPAN;
enum { BadgeWidth = 1040, BadgeHeight = 1160, BadgeSamples = 4 };

static BADGE_SPAN BadgeSpanAt(const BADGE_POINT *points, size_t count, int y)
{
    if (y < points[0].Y || y >= points[count - 1].Y) return (BADGE_SPAN){0, 0};
    while (y >= points[1].Y) ++points;
    int dy = y - points[0].Y, height = points[1].Y - points[0].Y;
    return (BADGE_SPAN){
        points[0].Left + (points[1].Left - points[0].Left) * dy / height,
        points[0].Right + (points[1].Right - points[0].Right) * dy / height
    };
}

static void RenderBadge(GOP_PIXEL *pixels, int width, int height, BADGE_STATUS status)
{
    static const GOP_PIXEL colors[] = {{150,150,150,0}, {174,237,8,0}, {54,184,255,0}, {85,72,255,0}};
    // Only the upper left quarter of the frame is needed.
    static const BADGE_POINT frame[] = {
        {0,520,520}, {1,508,520}, {4,496,520}, {10,483,520}, {32,446,520},
        {34,442,506}, {40,432,493}, {270,46,103}, {278,34,90}, {290,22,70},
        {297,16,59}, {309,9,44}, {324,3,35}, {340,1,32}, {580,1,32}
    };
    static const BADGE_POINT letter[] = {
        {288,373,926}, {436,251,819}, {436,251,448}, {522,180,377}, {522,180,742},
        {537,168,757}, {658,251,871}, {658,656,871}, {736,594,804}, {736,233,804}, {878,125,682}
    };
    const GOP_PIXEL color = colors[status];
    const int samples = BadgeSamples * BadgeSamples;
    for (int row = 0; row < height; ++row) {
        BADGE_SPAN rim[BadgeSamples], stroke[BadgeSamples];
        int fold[BadgeSamples];
        for (int i = 0; i < BadgeSamples; ++i) {
            int y = ((row * BadgeSamples + i) * BadgeHeight + BadgeHeight / 2) / (height * BadgeSamples);
            int top = y < BadgeHeight / 2 ? y : BadgeHeight - 1 - y;
            rim[i] = BadgeSpanAt(frame, sizeof(frame) / sizeof(frame[0]), top);
            stroke[i] = BadgeSpanAt(letter, sizeof(letter) / sizeof(letter[0]), y);
            fold[i] = y >= 537 && y < 658 ? 168 + (y - 537) * 257 / 121 : 0;
        }
        for (int col = 0; col < width; ++col) {
            int outside = 0, border = 0, gray = 0;
            for (int j = 0; j < BadgeSamples; ++j) {
                int x = ((col * BadgeSamples + j) * BadgeWidth + BadgeWidth / 2) / (width * BadgeSamples);
                int edge = x < BadgeWidth / 2 ? x : BadgeWidth - 1 - x;
                for (int i = 0; i < BadgeSamples; ++i) {
                    if (edge < rim[i].Left) ++outside;
                    else if (edge < rim[i].Right) ++border;
                    else if (x >= stroke[i].Left && x < stroke[i].Right) gray += x < fold[i] ? 194 : 255;
                    else gray += 13;
                }
            }
            if (outside == samples) continue;
            GOP_PIXEL *p = &pixels[row * width + col];
            gray += samples / 2;
            p->Blue = (uint8_t)((p->Blue * outside + color.Blue * border + gray) / samples);
            p->Green = (uint8_t)((p->Green * outside + color.Green * border + gray) / samples);
            p->Red = (uint8_t)((p->Red * outside + color.Red * border + gray) / samples);
            p->Reserved = 0;
        }
    }
}

static int DrawGopBadge(EFI_BOOT_SERVICES *boot, EFI_HANDLE handle, BADGE_STATUS status)
{
    void *interface = NULL;
    if (handle == NULL || boot->HandleProtocol(handle, &mGopGuid, &interface) != EFI_SUCCESS) return 0;
    GOP *gop = interface;
    if (gop == NULL || gop->Blt == NULL || gop->Mode == NULL || gop->Mode->Info == NULL ||
        gop->Mode->InfoSize < sizeof(GOP_INFO)) return 0;
    size_t screenWidth = gop->Mode->Info->HorizontalResolution;
    size_t screenHeight = gop->Mode->Info->VerticalResolution;
    size_t height = screenHeight / 90 * 4;
    if (height < 36) height = 36;
    if (height > 96) height = 96;
    size_t width = (height * BadgeWidth + BadgeHeight / 2) / BadgeHeight, margin = height / 3;
    if (screenWidth < width + margin || screenHeight < height + margin) return 0;

    void *buffer = NULL;
    size_t stride = width * sizeof(GOP_PIXEL);
    if (boot->AllocatePool(4, height * stride, &buffer) != EFI_SUCCESS || buffer == NULL) return 0;
    GOP_PIXEL *pixels = buffer;
    size_t left = screenWidth - width - margin;
    EFI_STATUS result = gop->Blt(gop, pixels, GopVideoToBltBuffer, left, margin, 0, 0, width, height, stride);
    if (!EFI_ERROR(result)) {
        RenderBadge(pixels, (int)width, (int)height, status);
        result = gop->Blt(gop, pixels, GopBltBufferToVideo, 0, 0, left, margin, width, height, stride);
    }
    boot->FreePool(buffer);
    return !EFI_ERROR(result);
}

static int DrawGraphicsBadge(EFI_SYSTEM_TABLE *system, BADGE_STATUS status)
{
    EFI_BOOT_SERVICES *boot = system->BootServices;
    if (boot->HandleProtocol == NULL || boot->AllocatePool == NULL || boot->FreePool == NULL) return 0;
    if (DrawGopBadge(boot, system->ConsoleOutHandle, status)) return 1;
    if (boot->LocateHandleBuffer == NULL) return 0;
    size_t count = 0;
    EFI_HANDLE *handles = NULL;
    const uint32_t byProtocol = 2;
    if (boot->LocateHandleBuffer(byProtocol, &mGopGuid, NULL, &count, &handles) != EFI_SUCCESS || handles == NULL)
        return 0;
    int drawn = 0;
    for (size_t i = 0; i < count; ++i)
        if (handles[i] != system->ConsoleOutHandle) drawn |= DrawGopBadge(boot, handles[i], status);
    boot->FreePool(handles);
    return drawn;
}

static void DrawTextBadge(EFI_TEXT_OUTPUT *console, BADGE_STATUS status)
{
    if (console == NULL || console->Mode == NULL || console->QueryMode == NULL ||
        console->SetCursorPosition == NULL || console->OutputString == NULL || console->Mode->Mode < 0) return;
    EFI_TEXT_OUTPUT_MODE previous = *console->Mode;
    size_t columns, rows;
    if (EFI_ERROR(console->QueryMode(console, (size_t)previous.Mode, &columns, &rows)) ||
        columns < 2 || rows == 0 || previous.CursorColumn < 0 || previous.CursorRow < 0 ||
        (size_t)previous.CursorColumn >= columns || (size_t)previous.CursorRow >= rows) return;
    int framed = columns >= 4;
    if (EFI_ERROR(console->SetCursorPosition(console, columns - (framed ? 4 : 2), 0))) return;

    static const size_t attributes[] = {0x07, 0x0A, 0x0E, 0x0C};
    static const CHAR16 mark[][2] = {{'[', 0}, {'S', 0}, {']', 0}};
    for (int i = framed ? 0 : 1; i <= (framed ? 2 : 1); ++i) {
        if (console->SetAttribute != NULL) console->SetAttribute(console, i == 1 ? 0x0F : attributes[status]);
        if (EFI_ERROR(console->OutputString(console, mark[i]))) break;
    }
    if (console->SetAttribute != NULL) console->SetAttribute(console, (size_t)previous.Attribute);
    console->SetCursorPosition(console, (size_t)previous.CursorColumn, (size_t)previous.CursorRow);
}

static int DrawGopQr(EFI_BOOT_SERVICES *boot, EFI_HANDLE handle, const uint8_t *modules, int count)
{
    void *interface = NULL;
    if (handle == NULL || boot->HandleProtocol == NULL ||
        boot->AllocatePool == NULL || boot->FreePool == NULL) return 0;
    if (boot->HandleProtocol(handle, &mGopGuid, &interface) != EFI_SUCCESS) return 0;
    GOP *gop = interface;
    if (gop == NULL || gop->Blt == NULL || gop->Mode == NULL || gop->Mode->Info == NULL ||
        gop->Mode->InfoSize < sizeof(GOP_INFO)) return 0;
    size_t screenWidth = gop->Mode->Info->HorizontalResolution;
    size_t screenHeight = gop->Mode->Info->VerticalResolution;
    if (screenWidth == 0 || screenHeight == 0) return 0;

    // Four-module quiet zone at the smallest still readable module size.
    const int quiet = 4;
    int total = count + quiet * 2;
    int scale = 2;
    if ((size_t)total * (size_t)scale + 8 > screenHeight ||
        (size_t)total * (size_t)scale + 8 > screenWidth) scale = 1;
    if ((size_t)total * (size_t)scale + 8 > screenHeight ||
        (size_t)total * (size_t)scale + 8 > screenWidth) scale = 1;
    size_t dimension = (size_t)total * (size_t)scale;
    size_t margin = (size_t)scale * 2;
    if (dimension + margin > screenWidth || dimension + margin > screenHeight) return 0;

    void *buffer = NULL;
    size_t stride = dimension * sizeof(GOP_PIXEL);
    if (boot->AllocatePool(4, dimension * stride, &buffer) != EFI_SUCCESS || buffer == NULL) return 0;
    GOP_PIXEL *pixels = buffer;
    const GOP_PIXEL background = {0, 0, 0, 0}, module = {230, 230, 230, 0};
    for (size_t i = 0; i < dimension * dimension; ++i) pixels[i] = background;
    for (int y = 0; y < count; ++y) {
        for (int x = 0; x < count; ++x) {
            if (!modules[y * count + x]) continue;
            for (int dy = 0; dy < scale; ++dy) {
                GOP_PIXEL *row = &pixels[((size_t)(quiet * scale + y * scale + dy)) * dimension +
                    (size_t)quiet * scale + (size_t)x * scale];
                for (int dx = 0; dx < scale; ++dx) row[dx] = module;
            }
        }
    }
    EFI_STATUS result = gop->Blt(gop, pixels, GopBltBufferToVideo, 0, 0, margin, margin,
        dimension, dimension, stride);
    boot->FreePool(buffer);
    return !EFI_ERROR(result);
}

static int DrawGraphicsQr(EFI_SYSTEM_TABLE *system, const uint8_t *modules, int count)
{
    EFI_BOOT_SERVICES *boot = system->BootServices;
    if (boot->HandleProtocol == NULL || boot->AllocatePool == NULL || boot->FreePool == NULL) return 0;
    if (DrawGopQr(boot, system->ConsoleOutHandle, modules, count)) return 1;
    if (boot->LocateHandleBuffer == NULL) return 0;
    size_t handlesCount = 0;
    EFI_HANDLE *handles = NULL;
    const uint32_t byProtocol = 2;
    if (boot->LocateHandleBuffer(byProtocol, &mGopGuid, NULL, &handlesCount, &handles) != EFI_SUCCESS ||
        handles == NULL) return 0;
    int drawn = 0;
    for (size_t i = 0; i < handlesCount; ++i)
        if (handles[i] != system->ConsoleOutHandle) drawn |= DrawGopQr(boot, handles[i], modules, count);
    boot->FreePool(handles);
    return drawn;
}

#endif
