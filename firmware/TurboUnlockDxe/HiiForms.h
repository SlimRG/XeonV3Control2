#ifndef TURBO_UNLOCK_HII_FORMS_H
#define TURBO_UNLOCK_HII_FORMS_H

#include "FirmwareTypes.h"

/* Minimal HII forms reader: locates a ONE_OF question by its prompt text and
 * returns the varstore offset plus the option value matching a label. It only
 * touches the exported package list bytes, so it is unit-testable natively. */

#define HII_PACKAGE_FORMS 0x02
#define HII_PACKAGE_STRINGS 0x04
#define HII_MAX_VARSTORES 8
#define HII_STRING_DEPTH 4

typedef struct {
    const uint8_t *Data;
    size_t Length;
    size_t Blocks;
} HII_STRINGS;

typedef struct {
    EFI_GUID Guid;
    uint16_t Id;
    uint16_t Size;
    const char *Name;
} HII_VARSTORE;

typedef struct {
    const char *const *Prompts; /* accepted prompt spellings */
    size_t PromptCount;
    const char *VarStore;
    const char *const *Labels; /* canonical label for code 1, 2, ... */
    size_t OptionCount;
} HII_POLICY_TARGET;

typedef struct {
    int Found;
    EFI_GUID Guid;
    uint16_t Offset;
    uint16_t Width;
    uint8_t OptionValues[4]; /* IntelSetup option value for code 1, 2, ... */
} HII_POLICY;

static uint16_t HiiRead16(const uint8_t *bytes)
{
    return (uint16_t)(bytes[0] | (uint16_t)bytes[1] << 8);
}

static size_t HiiRead24(const uint8_t *bytes)
{
    return (size_t)bytes[0] | (size_t)bytes[1] << 8 | (size_t)bytes[2] << 16;
}

static int HiiEqualBytes(const uint8_t *left, const uint8_t *right, size_t size)
{
    for (size_t i = 0; i < size; ++i)
        if (left[i] != right[i]) return 0;
    return 1;
}

static int HiiEqualText(const char *left, const char *right, size_t size)
{
    for (size_t i = 0; i < size; ++i)
        if (left[i] != right[i]) return 0;
    return left[size] == 0 && right[size] == 0;
}

static CHAR16 HiiLower(CHAR16 character)
{
    return character >= 'A' && character <= 'Z' ? (CHAR16)(character + ('a' - 'A')) : character;
}

/* Case-insensitive prefix match: a label such as "disable" accepts "Disable"
 * and "Disabled", so option wording variants map to the same policy code. */
static int HiiStringMatches(const CHAR16 *text, const char *ascii)
{
    if (text == NULL) return 0;
    for (; *ascii != 0; ++text, ++ascii) {
        if (HiiLower(*text) != HiiLower((CHAR16)*ascii)) return 0;
    }
    return 1;
}

static int HiiStringsInit(HII_STRINGS *strings, const uint8_t *package, size_t length)
{
    if (length < 52) return 0;
    uint32_t header = (uint32_t)(package[4] | package[5] << 8 | package[6] << 16 | (uint32_t)package[7] << 24);
    uint32_t blocks = (uint32_t)(package[8] | package[9] << 8 | package[10] << 16 | (uint32_t)package[11] << 24);
    if (header < 52 || blocks < header || blocks >= length) return 0;
    strings->Data = package;
    strings->Length = length;
    strings->Blocks = blocks;
    return 1;
}

static const CHAR16 *HiiStringLookupDepth(const HII_STRINGS *strings, uint16_t id, int depth)
{
    if (id == 0 || depth > HII_STRING_DEPTH) return NULL;
    const uint8_t *package = strings->Data;
    size_t length = strings->Length;
    size_t cursor = strings->Blocks;
    size_t index = 1;
    while (cursor < length) {
        uint8_t type = package[cursor++];
        if (type == 0x00) return NULL;
        int word = type == 0x16 || type == 0x20 || type == 0x21;
        if ((word && length - cursor < 2) || (type == 0x22 && cursor == length)) return NULL;
        size_t operand = word ? HiiRead16(package + cursor) : type == 0x22 ? package[cursor] : 0;
        cursor += word ? 2 : type == 0x22 ? 1 : 0;
        if (type == 0x20) {
            if (index == id) return HiiStringLookupDepth(strings, (uint16_t)operand, depth + 1);
            ++index;
            continue;
        }
        if (type != 0x14 && type != 0x16 && type != 0x21 && type != 0x22) return NULL;
        size_t count = type == 0x14 ? 1 : operand;
        for (size_t i = 0; i < count; ++i) {
            if (index == id) {
                if (type == 0x21 || type == 0x22) return NULL;
                return (const CHAR16 *)(package + cursor);
            }
            if (type == 0x21 || type == 0x22) {
                ++index;
                continue;
            }
            while (cursor + 1 < length && HiiRead16(package + cursor) != 0) cursor += 2;
            if (cursor + 1 >= length) return NULL;
            cursor += 2;
            ++index;
        }
    }
    return NULL;
}

static const CHAR16 *HiiStringLookup(const HII_STRINGS *strings, uint16_t id)
{
    return HiiStringLookupDepth(strings, id, 0);
}

/* Reads the option block that follows a ONE_OF opcode until its matching END
 * and records the option value of every policy label. */
static void HiiReadOptions(const uint8_t *ops, size_t length, const HII_STRINGS *strings,
    const HII_POLICY_TARGET *target, HII_POLICY *policy)
{
    size_t nested = 0;
    for (size_t cursor = 0; cursor < length; ) {
        if (cursor + 2 > length) return;
        uint8_t opcode = ops[cursor];
        uint8_t header = ops[cursor + 1];
        size_t opLength = header & 0x7F;
        int opensScope = (header & 0x80) != 0;
        if (opLength < 2 || opLength > length - cursor) return;
        const uint8_t *op = ops + cursor;
        if (opcode == 0x29) {
            if (nested == 0) return;
            --nested;
        } else if (opcode == 0x09 && opLength >= 7 && op[5] == 0) {
            const CHAR16 *label = HiiStringLookup(strings, HiiRead16(op + 2));
            for (size_t i = 0; i < target->OptionCount; ++i)
                if (HiiStringMatches(label, target->Labels[i])) policy->OptionValues[i] = op[6];
        }
        if (opensScope) ++nested;
        cursor += opLength;
    }
}

static int HiiPromptMatches(const HII_POLICY_TARGET *target, const CHAR16 *prompt)
{
    for (size_t i = 0; i < target->PromptCount; ++i)
        if (HiiStringMatches(prompt, target->Prompts[i])) return 1;
    return 0;
}

static int HiiReadPolicy(const uint8_t *forms, size_t length, const HII_STRINGS *strings,
    const HII_POLICY_TARGET *targets, size_t targetCount, HII_POLICY *policies)
{
    HII_VARSTORE stores[HII_MAX_VARSTORES];
    size_t storeCount = 0;
    for (size_t cursor = 4; cursor + 2 <= length; ) {
        uint8_t opcode = forms[cursor];
        uint8_t header = forms[cursor + 1];
        size_t opLength = header & 0x7F;
        int opensScope = (header & 0x80) != 0;
        if (opLength < 2 || opLength > length - cursor) return 0;
        const uint8_t *op = forms + cursor;
        if (opcode == 0x24 && opLength >= 23 && op[opLength - 1] == 0 && storeCount < HII_MAX_VARSTORES) {
            HII_VARSTORE *store = &stores[storeCount++];
            store->Guid.Data1 = op[2] | (uint32_t)op[3] << 8 | (uint32_t)op[4] << 16 | (uint32_t)op[5] << 24;
            store->Guid.Data2 = HiiRead16(op + 6);
            store->Guid.Data3 = HiiRead16(op + 8);
            for (size_t i = 0; i < 8; ++i) store->Guid.Data4[i] = op[10 + i];
            store->Id = HiiRead16(op + 18);
            store->Size = HiiRead16(op + 20);
            store->Name = (const char *)(op + 22);
        }
        if (opcode == 0x05 && opLength >= 14) {
            const CHAR16 *prompt = HiiStringLookup(strings, HiiRead16(op + 2));
            for (size_t t = 0; t < targetCount; ++t) {
                if (policies[t].Found || !HiiPromptMatches(&targets[t], prompt)) continue;
                if (!opensScope || (op[13] & 0x03) != 0) continue;
                HII_POLICY candidate = {0};
                HiiReadOptions(forms + cursor + opLength, length - cursor - opLength, strings,
                    &targets[t], &candidate);
                uint16_t storeId = HiiRead16(op + 8);
                uint16_t offset = HiiRead16(op + 10);
                for (size_t s = 0; s < storeCount; ++s) {
                    if (stores[s].Id != storeId || offset + 1 > stores[s].Size ||
                        !HiiEqualText(stores[s].Name, targets[t].VarStore, 10))
                        continue;
                    policies[t] = candidate;
                    policies[t].Found = 1;
                    policies[t].Guid = stores[s].Guid;
                    policies[t].Offset = offset;
                    policies[t].Width = 1;
                }
            }
        }
        if (opcode == 0x07 && opLength >= 14) {
            const CHAR16 *prompt = HiiStringLookup(strings, HiiRead16(op + 2));
            for (size_t t = 0; t < targetCount; ++t) {
                if (policies[t].Found || !HiiPromptMatches(&targets[t], prompt)) continue;
                uint16_t storeId = HiiRead16(op + 8);
                uint16_t offset = HiiRead16(op + 10);
                size_t width = (size_t)1 << (op[12] & 0x03);
                for (size_t s = 0; s < storeCount; ++s) {
                    if (stores[s].Id != storeId || offset + width > stores[s].Size ||
                        !HiiEqualText(stores[s].Name, targets[t].VarStore, 10))
                        continue;
                    policies[t].Found = 1;
                    policies[t].Guid = stores[s].Guid;
                    policies[t].Offset = offset;
                    policies[t].Width = (uint8_t)width;
                }
            }
        }
        cursor += opLength;
    }
    return 1;
}

/* Parses one exported HII package list. Policies not found stay zeroed. */
#define HII_MAX_FORMS 16
static int HiiFindPolicy(const uint8_t *list, size_t size, const HII_POLICY_TARGET *targets,
    size_t targetCount, HII_POLICY *policies)
{
    if (list == NULL || size < 24) return 0;
    // A package list can carry several forms packages (one per form); the timing
    // questions are not necessarily in the first one.
    const uint8_t *formsPackages[HII_MAX_FORMS];
    size_t formsLengths[HII_MAX_FORMS];
    size_t formsCount = 0;
    const uint8_t *stringsPackage = NULL;
    size_t stringsLength = 0;
    size_t cursor = 20;
    while (cursor + 4 <= size) {
        size_t length = HiiRead24(list + cursor);
        uint8_t type = list[cursor + 3];
        if (length < 4 || length > size - cursor) break;
        const uint8_t *package = list + cursor;
        if (type == HII_PACKAGE_FORMS && formsCount < HII_MAX_FORMS) {
            formsPackages[formsCount] = package;
            formsLengths[formsCount++] = length;
        }
        if (type == HII_PACKAGE_STRINGS && stringsPackage == NULL && length > 52 &&
            HiiEqualBytes(package + 46, (const uint8_t *)"en-US", 5) && package[51] == 0) {
            stringsPackage = package;
            stringsLength = length;
        }
        cursor += length;
        if (cursor & 3) cursor = (cursor + 3) & ~(size_t)3;
    }
    if (formsCount == 0 || stringsPackage == NULL) return 0;
    HII_STRINGS strings;
    if (!HiiStringsInit(&strings, stringsPackage, stringsLength)) return 0;
    for (size_t i = 0; i < formsCount; ++i)
        if (!HiiReadPolicy(formsPackages[i], formsLengths[i], &strings, targets, targetCount, policies)) return 0;
    return 1;
}

#endif
