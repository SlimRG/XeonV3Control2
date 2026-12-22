"""Build the HII package for the TurboBoost Unlock setup page (UEFI IFR)."""

import re
import struct
import sys
import uuid
from pathlib import Path


def pack(fmt, *values):
    return struct.pack("<" + fmt, *values)


def package(kind, data):
    return pack("I", (4 + len(data)) | (kind << 24)) + data


def opcode(code, data=b"", scope=False):
    return pack("BB", code, (len(data) + 2) | (0x80 if scope else 0)) + data


def generate(output):
    headers = ("SetupProtocol.h", "SetupSettings.h", "SetupValues.h")
    definitions = "\n".join(Path(__file__).with_name(name).read_text(encoding="utf-8") for name in headers)
    constants = dict(re.findall(r"^#define (\w+) (\d+)$", definitions, re.M))
    form_id = int(constants["SETUP_FORM_ID"])
    # One place for every SETUP_SETTINGS offset used by this form. The generated
    # header asserts each value against offsetof(), so a struct change fails the build.
    field = {
        "TurboBoostUnlock": 2, "Undervolt": 3, "SaReduction": 6, "AllReduction": 7,
        "SocketReduction": 9, "LongLimit": 36, "ShortLimit": 38, "Tau": 40,
        "BugFivr": 41, "PowerMask": 42, "Vccin": 43, "IccMax": 45, "C1e": 47,
        "PowerCtlPolicy": 48, "Epb": 49, "Workload": 50, "TStates": 51,
        "PowerTechnology": 52, "PerfPLimit": 53, "FivrEfficiency": 54,
    }
    sockets = int(constants["SETUP_SOCKET_LIMIT"])
    limits = (int(constants["SETUP_CORE_LIMIT"]), int(constants["SETUP_CACHE_LIMIT"]))
    guid_parts = [int(part, 16) for part in re.findall(r"0x[0-9A-Fa-f]+", re.search(r"^#define SETUP_GUID (.+)$", definitions, re.M)[1])]
    guid = pack("IHH8B", *guid_parts)

    strings = ["English"]

    def token(string):
        if string not in strings:
            strings.append(string)
        return strings.index(string) + 1

    def question(offset, name, help_text):
        return pack("HHHHHB", token(name), token(help_text), offset + 1, 1, offset, 0)

    end = opcode(0x29)

    per_socket_condition = None

    def one_of(offset, name, help_text, options, default, per_socket=None):
        nonlocal per_socket_condition
        data = opcode(0x05, question(offset, name, help_text) + pack("BBBB", 0x10, 0, max(v for v, _ in options), 0), True)
        for value, label in options:
            option = opcode(0x09, pack("HBBB", token(label), 0x10 if value == default else 0, 0, value))
            if value == per_socket:
                per_socket_condition = len(forms) + len(data) + 2
                option = opcode(0x0A, scope=True) + opcode(0x46) + option + end
            data += option
        return data + end

    def show_if(offset, value):
        # An EQ_ID_VAL followed by NOT is a scoped IFR expression.
        return opcode(0x0A, scope=True) + opcode(0x12, pack("HH", offset + 1, value), True) + opcode(0x17) + end

    def heading(label):
        return opcode(0x02, pack("HHB", token(label), 0, 0))

    def status(label, value, help_text):
        return opcode(0x03, pack("HHH", token(label), token(help_text), value))

    def conditional_row(rows, body):
        # The DXE replaces TRUE with FALSE for each available row before registration.
        rows.append(len(forms) + 2)
        return opcode(0x0A, scope=True) + opcode(0x46) + body + end

    def numeric(offset, name, help_text, maximum):
        return opcode(0x07, question(offset, name, help_text) + pack("BBBB", 0x10, 0, maximum, 1))

    def numeric2(offset, name, help_text, maximum, minimum=0):
        return opcode(0x07, question(offset, name, help_text) + pack("BHHH", 0x11, minimum, maximum, 1))

    def reductions(offset, label):        return b"".join(opcode(0x07, question(offset + i, f"{label} {domain} reduction (mV)",
            "Enter a reduction in mV. 60 means -60 mV. Zero leaves the current offset unchanged.") +
            pack("BBBB", 0x10, 0, limit, 1)) for i, (domain, limit) in enumerate(zip(("Core", "Cache"), limits)))

    def sa_row():
        limit = int(constants["SETUP_SA_LIMIT"])
        return opcode(0x07, question(6, "  System Agent reduction (mV)",
            f"Enter a reduction in mV for the System Agent. {limit} means -{limit} mV, the maximum. Zero leaves it unchanged.") +
            pack("BBBB", 0x10, 0, limit, 1))

    title = token("TurboBoost Unlock")
    help_id = token("Save changes in the firmware browser, then restart to apply them.")
    platform_setup = uuid.UUID("93039971-8545-4b04-b45e-32eb8326040e").bytes_le
    variable_size = 56  # sizeof(SETUP_SETTINGS): the HII varstore must match the variable
    forms = opcode(0x0E, guid + pack("HHB", title, help_id, 1) + platform_setup, True)
    forms += opcode(0x24, guid + pack("HH", 1, variable_size) + b"TurboSettings\0")
    forms += opcode(0x5C, pack("HH", token("Standard defaults"), 0))
    forms += opcode(0x01, pack("HH", form_id, title), True)
    source = token("Unknown")
    s3 = token("Not prepared")
    version = token(re.search(r'^#define TURBO_UNLOCK_VERSION "([^"]+)"$', definitions, re.M)[1])
    forms += heading("CURRENT STATUS")
    forms += status("Driver version", version, "Version of the TurboBoost Unlock driver.")
    forms += status("Settings source", source, "Saved UEFI settings take priority over the BIOS image. Review an invalid profile before saving.")
    cpu_tokens, cpu_conditions = [], []
    for label in [f"CPU{i}" for i in range(sockets)] + ["Activation"]:
        # Each CPU needs its own HII token even when the initial text is identical.
        strings.append("Pending")
        cpu_tokens.append(len(strings))
        forms += conditional_row(cpu_conditions, status(label, len(strings),
            "Result for this boot. A configured ratio is not a measured CPU frequency. Choose Full for details."))
    forms += status("S3 resume", s3, "Preparation for sleep. This does not verify a wake cycle.")
    forms += heading(" ") + heading("CONFIGURATION")
    forms += one_of(field["TurboBoostUnlock"], "TurboBoost Unlock", "Press F10 to save changes. Restart to apply them.", ((0, "Disabled"), (1, "Enabled")), 1)
    forms += show_if(field["TurboBoostUnlock"], 1)
    forms += one_of(field["Undervolt"], "Undervolt", "Use the BIOS image profile, disable offsets, or set Core and Cache for all CPUs or each CPU separately. Only the image profile can enable Bug FIVR.",
                    ((0, "BIOS image profile"), (1, "Disabled"), (2, "All CPUs"), (3, "Per CPU")), 0, per_socket=3)
    forms += show_if(field["Undervolt"], 2) + reductions(field["AllReduction"], "  All CPUs") + sa_row() + end
    forms += show_if(field["Undervolt"], 3)
    slot_conditions = []
    for i in range(sockets):
        forms += conditional_row(slot_conditions, reductions(field["SocketReduction"] + 2 * i, f"  CPU{i}"))
    forms += end + end
    forms += heading("POWER LIMITS")
    power_limit = int(constants["SETUP_POWER_LIMIT"])
    forms += numeric2(field["LongLimit"], "Long Duration Power Limit (W)",
        f"Package power limit 1 in watts (0 leaves the register unchanged, maximum {power_limit}).", power_limit)
    forms += numeric2(field["ShortLimit"], "Short Duration Power Limit (W)",
        f"Package power limit 2 in watts (0 leaves the register unchanged, maximum {power_limit}).", power_limit)
    forms += numeric(field["Tau"], "Time Window (s)",
        f"PL1 averaging window in seconds (0 leaves the register unchanged, maximum {constants['SETUP_TAU_LIMIT']}).",
        int(constants["SETUP_TAU_LIMIT"]))
    forms += one_of(field["BugFivr"], "Bug FIVR",
        "Enabled applies the VCCIN setpoint below. Disabled leaves the FIVR setpoint untouched.",
        ((0, "Disabled"), (1, "Enabled")), 0)
    forms += numeric2(field["Vccin"], "VCCIN setpoint (1/1024 V)",
        "SVID setpoint: 0x667-0x867 (1.600-2.100 V). Applied only when Bug FIVR is Enabled.", 0x867, 0x667)
    forms += one_of(field["PowerMask"], "PL1/PL2 control",
        "Which package power limits the driver enforces. Both keeps the current behaviour; Neither leaves the register's enable bits untouched.",
        ((0, "Both"), (1, "PL1 only"), (2, "PL2 only"), (3, "Neither")), 0)
    forms += one_of(field["TStates"], "ACPI T-States",
        "Disabled turns off ACPI T-state throttling. The driver mirrors the value the platform holds.",
        ((1, "Disabled"), (2, "Enabled")), 1)
    forms += one_of(field["FivrEfficiency"], "FIVR Efficiency Management",
        "Disabled keeps the FIVR in its high-performance state for a steadier undervolt. Applied only while FIVR Faults is enabled.",
        ((1, "Disabled"), (2, "Enabled")), 1)
    forms += one_of(field["PerfPLimit"], "PERF_P_LIMIT_EN",
        "Disabled removes the internal performance P-limit. The driver mirrors the value the platform holds.",
        ((1, "Disabled"), (2, "Enabled")), 1)
    forms += one_of(field["PowerTechnology"], "Power Technology",
        "Custom exposes the platform's manual power settings. The driver mirrors the value the platform holds.",
        ((1, "Disabled"), (2, "Energy Efficient"), (3, "Custom")), 3)
    forms += one_of(field["C1e"], "CPU C1E",
        "Disabled prevents the package from dropping its P-state in the C1 halt state.",
        ((1, "Enabled"), (2, "Disabled")), 2)
    forms += one_of(field["PowerCtlPolicy"], "Power control (MSR 0x1FC)",
        "Performance: disables Energy Efficient Turbo and dynamic power/performance switching, and keeps package C-state latency negotiation enabled. Unchanged leaves the register as is.",
        ((0, "Unchanged"), (1, "Performance")), 0)
    forms += numeric(field["Epb"], "EPB",
        "Energy Performance Bias: 1 means performance (bias 0), 16 means maximum power saving. Zero leaves it unchanged.",
        16)
    forms += one_of(field["Workload"], "Workload configuration",
        "Uncore workload hint. The field stores the hint plus one.",
        ((1, "Balanced"), (3, "I/O sensitive")), 3)
    forms += numeric2(field["IccMax"], "IccMax (1/4 A)",
        f"Package current limit in 1/4 A units (0 leaves the register unchanged, maximum {constants['SETUP_ICC_LIMIT']}).",
        int(constants["SETUP_ICC_LIMIT"]))
    forms += heading(" ") + heading("BOOT APPEARANCE")
    forms += one_of(4, "Display mode", "Full shows the boot report. Compact shows S at top right.\r\n\r\nGray: disabled.\r\nTeal: applied, S3 prepared. Verify after waking.\r\nAmber: S3 not ready or CPU profile mismatch.\r\nRed: activation or settings error. Select Full for details.",
                    ((0, "Full"), (1, "Compact")), 0)
    forms += show_if(4, 0) + one_of(5, "Display duration", "How long to show the full report. Zero adds no delay.",
                    tuple((value, f"{value} s") for value in (0, 2, 5, 10)), 10) + end
    forms += end + end

    lang = b"en-US\0"
    header_size = 46 + len(lang)
    string_blocks = pack("II", header_size, header_size) + bytes(32) + pack("H", 1) + lang
    string_blocks += b"".join(b"\x14" + string.encode("utf-16-le") + b"\0\0" for string in strings) + b"\0"
    data = package(2, forms) + package(4, string_blocks) + package(0xDF, b"")
    data = guid + pack("I", 20 + len(data)) + data
    per_socket_condition += 24
    assert data[per_socket_condition:per_socket_condition + 2] == opcode(0x46)
    for conditions in (slot_conditions, cpu_conditions):
        for i, offset in enumerate(conditions):
            conditions[i] = offset + 24
            assert data[offset + 24:offset + 26] == opcode(0x46)

    lines = ["/* Generated by build_setup_form.py. */", "static uint8_t mSetupPackages[] = {"]
    for i in range(0, len(data), 16):
        lines.append("    " + ", ".join(f"0x{b:02x}" for b in data[i:i + 16]) + ",")
    lines += ["};", f"enum {{ SetupPerSocketCondition = {per_socket_condition} }};",
              "static const size_t mSetupSlotConditions[] = {" + ", ".join(map(str, slot_conditions)) + "};",
              "static const size_t mSetupCpuConditions[] = {" + ", ".join(map(str, cpu_conditions)) + "};",
              "static const uint16_t mSetupCpuTokens[] = {" + ", ".join(map(str, cpu_tokens)) + "};",
              f"enum {{ SetupSourceToken = {source}, SetupS3Token = {s3} }};",
              f'_Static_assert({variable_size} == sizeof(SETUP_SETTINGS) && offsetof(SETUP_VALUES, Socket) == 7 &&',
              '    offsetof(SETUP_VALUES, All) == 5 && offsetof(SETUP_VALUES, Reserved) == 4 &&',
              '    offsetof(SETUP_VALUES, Pause) == 3 && offsetof(SETUP_VALUES, Display) == 2 &&',
              '    offsetof(SETUP_VALUES, Undervolt) == 1 && offsetof(SETUP_VALUES, Enabled) == 0, "HII storage layout");',
              '_Static_assert(offsetof(SETUP_SETTINGS, Values) == 2 &&',
              '    offsetof(SETUP_SETTINGS, LongLimit) == ' + str(field["LongLimit"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, ShortLimit) == ' + str(field["ShortLimit"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, Tau) == ' + str(field["Tau"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, BugFivr) == ' + str(field["BugFivr"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, PowerMask) == ' + str(field["PowerMask"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, Vccin) == ' + str(field["Vccin"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, IccMax) == ' + str(field["IccMax"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, C1e) == ' + str(field["C1e"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, PowerCtlPolicy) == ' + str(field["PowerCtlPolicy"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, Epb) == ' + str(field["Epb"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, Workload) == ' + str(field["Workload"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, TStates) == ' + str(field["TStates"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, PowerTechnology) == ' + str(field["PowerTechnology"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, PerfPLimit) == ' + str(field["PerfPLimit"]) + ' &&',
              '    offsetof(SETUP_SETTINGS, FivrEfficiency) == ' + str(field["FivrEfficiency"]) + ', "HII question offsets");']
    output.write_text("\n".join(lines) + "\n", encoding="ascii")


if __name__ == "__main__":
    generate(Path(sys.argv[1]))
