#Requires AutoHotkey v2.0 64-bit
#SingleInstance Force

; ===== НАСТРОЙКИ =====
HP_NAME := "UGREEN"   ; Полное имя из первой строки на вкладке «Воспроизведение» в Windows
VM_INPUT := "Voicemeeter Input (VB-Audio Voicemeeter VAIO)"
HP_MIN := 6           ; Ниже 6% на этих наушниках нет звука
RECOVER_MME := true   ; Проверять наличие аудиосессии на выходе A1 (MME)
DB_MIN := -42         ; Усиление шины A при виртуальной громкости 1, дБ
DB_MAX := 0           ; Усиление шины A при виртуальной громкости 100, дБ
DB_FLOOR := -60       ; Усиление при громкости 0 (перед отключением звука), дБ
CURVE := 1.0          ; 1.0 = равномерно в дБ. Меньше 1 = быстрее падает у верха шкалы. Больше 1 = быстрее падает у низа
KEY_STEP := 1         ; Шаг клавиш громкости, %
BIG_JUMP := 12        ; Скачок уровня наушников больше этого значения = внешнее событие (смартфон, переподключение)
BUS_LIST := [0, 1]    ; Шины Voicemeeter: 0 = A, 1 = B. B у вас не используется, поэтому меняются обе
FADE_STEP := 0.7      ; Скорость плавного изменения: дБ за один шаг таймера (15 мс)
VM_DIR := "C:\Program Files (x86)\VB\Voicemeeter"   ; Папка Voicemeeter
STATE_FILE := A_ScriptDir "\state.ini"
; =====================

; В старых state.ini отсутствие hardware означало 50%. Для новой установки сохраняем 100%.
savedH := FileExist(STATE_FILE) ? IniRead(STATE_FILE, "state", "hardware", "50") : 100
H := IsInteger(savedH) && savedH >= HP_MIN && savedH <= 100 ? Integer(savedH) : 50
pendingH := 0
TraySetIcon A_WinDir "\System32\SndVol.exe", 1
A_IconTip := "VolumeStep - громкость через Voicemeeter"
A_TrayMenu.Delete()
A_TrayMenu.Add("Показать громкость", ShowCurrentVolume)
A_TrayMenu.Default := "Показать громкость"
A_TrayMenu.ClickCount := 1
A_TrayMenu.Add(HardwareCaption(H), ShowHardwareSettings)
STARTUP_LINK := A_Startup "\volume_step.lnk"
STARTUP_ITEM := "Запускать при входе в Windows"
A_TrayMenu.Add(STARTUP_ITEM, ToggleStartup)
RefreshStartup()
OnMessage(0x404, TrayNotification)  ; AHK_NOTIFYICON
A_TrayMenu.Add()
A_TrayMenu.Add("Перезапустить аудиодвижок", (*) => RestartEngine())
A_TrayMenu.Add("Перезапустить VolumeStep", (*) => Reload())
A_TrayMenu.Add("Выход", (*) => ExitApp())

osd := Gui("+AlwaysOnTop -Caption +ToolWindow +E0x08000020")
osd.BackColor := "202020"
osd.SetFont("s14 cWhite", "Segoe UI")
label := osd.Add("Text", "w170 Center")
osd.Show("Hide AutoSize")

; --- Voicemeeter Remote API ---
hMod := DllCall("LoadLibrary", "Str", VM_DIR "\VoicemeeterRemote64.dll", "Ptr")
if !hMod {
    MsgBox "Не найден файл VoicemeeterRemote64.dll в папке:`n" VM_DIR "`n`nПроверьте настройку VM_DIR.", "VolumeStep"
    ExitApp
}
pLogin := DllCall("GetProcAddress", "Ptr", hMod, "AStr", "VBVMR_Login", "Ptr")
pLogout := DllCall("GetProcAddress", "Ptr", hMod, "AStr", "VBVMR_Logout", "Ptr")
pSetF := DllCall("GetProcAddress", "Ptr", hMod, "AStr", "VBVMR_SetParameterFloat", "Ptr")
loggedIn := false
deviceEvents := AudioSink(0)
sliderEvents := AudioSink(1)
hpEvents := AudioSink(2)
OnExit(ExitHandler)

; Виртуальная громкость V (0-100). Хранится в файле состояния.
try
    V := Max(0, Min(100, Integer(IniRead(STATE_FILE, "state", "volume", 20))))
catch
    V := 20
sliderMuted := IniRead(STATE_FILE, "state", "mute", "0") = "1"
sliderReady := false

lastSet := 0
hpOnline := false
restartCooldown := 5000
lastRestart := -restartCooldown

try {
    SoundGetVolume(, HP_NAME)
    hpOnline := true
} catch {
    TrayTip "Не найдено устройство воспроизведения с именем «" HP_NAME "». Проверьте настройку HP_NAME.", "VolumeStep"
}

WriteSlider()
ConnectVm()
HpSet()
OnMessage(0x8051, AudioEvent)
WatchDevices()
OnMessage(0x218, PowerEvent)  ; WM_POWERBROADCAST

; Core Audio: IMMNotificationClient и IAudioEndpointVolumeCallback.
; Три объекта живут до выхода. В обработчиках Windows только ставим
; сообщение в очередь, все обращения к звуку выполняет основной поток.
class AudioSink {
    source := 0
    __New(kind) {
        this.kind := kind
        this.iid := kind ? "{657804FA-D6AD-4496-8A60-352752AF4F89}" : "{7991EEC9-7E89-4D85-8390-6C703CEC60C0}"
        this.table := Buffer(8 * A_PtrSize, 0)
        this.mem := Buffer(32, 0)
        this.ptr := this.mem.Ptr
        NumPut("Ptr", this.table.Ptr, "UInt", kind, this.mem)
        DllCall("ole32\CLSIDFromString", "WStr", this.iid, "Ptr", this.ptr + 16)
        methods := [AudioQuery, AudioAddRef, AudioRelease]
        if kind
            methods.Push(AudioNotify)
        else
            methods.Push(AudioState, AudioNotify, AudioNotify, AudioDefault, AudioProperty)
        for index, fn in methods
            NumPut("Ptr", CallbackCreate(fn), this.table, (index - 1) * A_PtrSize)
    }
    Detach() {
        if this.source {
            try ComCall(this.kind ? 4 : 7, this.source, "Ptr", this.ptr)
            this.source := 0
        }
    }
    Attach(device := "") {
        this.Detach()
        try {
            if this.kind {
                addr := SoundGetInterface("{5CDF2C82-841E-4546-9722-0CF74078229A}", , device)
                if !addr
                    return false
                obj := ComValue(13, addr, 1)
            } else
                obj := ComObject("{BCDE0395-E52F-467C-8E3D-C4579291692E}", "{A95664D2-9614-4F35-A746-DE8DB63617E6}")
            ComCall(this.kind ? 3 : 6, obj, "Ptr", this.ptr)
            this.source := obj
            return true
        } catch {
            return false
        }
    }
}

AudioQuery(self, iid, out) {
    ; IUnknown или интерфейс конкретного приёмника.
    if ((NumGet(iid, "Int64") = 0 && NumGet(iid, 8, "Int64") = 0x46000000000000C0)
        || (NumGet(iid, "Int64") = NumGet(self, 16, "Int64")
        && NumGet(iid, 8, "Int64") = NumGet(self, 24, "Int64"))) {
        NumPut("Ptr", self, out)
        AudioAddRef(self)
        return 0
    }
    NumPut("Ptr", 0, out)
    return 0x80004002
}
AudioAddRef(self) {
    return 2 ; Статические приёмники принадлежат скрипту до выхода.
}
AudioRelease(self) {
    return 1
}
AudioNotify(self, data) {
    DllCall("PostMessageW", "Ptr", A_ScriptHwnd, "UInt", 0x8051, "UPtr", NumGet(self, 8, "UInt"), "Ptr", 0)
    return 0
}
AudioState(self, id, state) {
    return AudioNotify(self, id)
}
AudioDefault(self, flow, role, id) {
    return 0
}
AudioProperty(self, id, key) {
    return 0
}

AudioEvent(kind, *) {
    if (kind = 0)
        SetTimer WatchDevices, -30
    else if (kind = 1)
        SetTimer ReadSlider, -1
    else
        SetTimer CheckWindowsVolume, -1
}

WatchDevices() {
    Critical
    if !deviceEvents.source
        deviceEvents.Attach()
    sliderEvents.Attach(VM_INPUT)
    hpEvents.Attach(HP_NAME)
    ReadSlider()
    CheckWindowsVolume()
    ; Резервный опрос только при недоступности подписки.
    if (!deviceEvents.source || !sliderEvents.source || (hpOnline && !hpEvents.source))
        SetTimer WatchDevices, -2000
}

TrayNotification(wParam, lParam, *) {
    if (lParam = 0x205 || lParam = 0x7B)  ; ПКМ или вызов контекстного меню
        RefreshStartup()
}

IsStartupLink() {
    if !FileExist(STARTUP_LINK)
        return false
    try {
        FileGetShortcut STARTUP_LINK, &target, , &args
        return target = A_ScriptFullPath
            || (target = A_AhkPath && Trim(args, ' "') = A_ScriptFullPath)
    } catch {
        return false
    }
}

RefreshStartup() {
    if IsStartupLink()
        A_TrayMenu.Check(STARTUP_ITEM)
    else
        A_TrayMenu.Uncheck(STARTUP_ITEM)
}

ToggleStartup(*) {
    try {
        if IsStartupLink()
            FileDelete STARTUP_LINK
        else if FileExist(STARTUP_LINK)
            TrayTip "В автозагрузке уже есть другой ярлык volume_step.lnk. Проверьте его в shell:startup.", "VolumeStep"
        else
            FileCreateShortcut A_AhkPath, STARTUP_LINK, A_ScriptDir, '"' A_ScriptFullPath '"', "VolumeStep"
    } catch as err {
        TrayTip "Не удалось изменить автозагрузку: " err.Message, "VolumeStep"
    } finally {
        RefreshStartup()
    }
}

HardwareCaption(level) {
    return "Аппаратный максимум: " level "%..."
}

ShowHardwareSettings(*) {
    static dialog := 0
    if !dialog {
        dialog := Gui("+AlwaysOnTop -MinimizeBox -MaximizeBox", "VolumeStep - " HP_NAME)
        dialog.SetFont("s10", "Segoe UI")
        dialog.AddText("w340", "Аппаратная громкость наушников при 100% в Windows:")
        dialog.AddText("vPercent w340 Center", "")
        bar := dialog.AddSlider("vLimit w340 Range" HP_MIN "-100 TickInterval10 ToolTip", H)
        bar.OnEvent("Change", (ctrl, *) => dialog["Percent"].Text := ctrl.Value "%")
        dialog.AddText("w340", "Чем выше максимум, тем громче звук на всей шкале.")
        dialog.AddButton("Default w120", "Применить").OnEvent("Click", ApplyHardware)
        dialog.AddButton("x+10 w100", "Отмена").OnEvent("Click", (*) => dialog.Hide())
        dialog.OnEvent("Escape", (*) => dialog.Hide())
    }
    dialog["Limit"].Value := H
    dialog["Percent"].Text := H "%"
    dialog.Show("AutoSize Center")
    dialog["Limit"].Focus()
}

ApplyHardware(btn, *) {
    global pendingH
    Critical
    level := btn.Gui["Limit"].Value
    btn.Gui.Hide()
    if (level = H)
        return
    try IniWrite level, STATE_FILE, "state", "hardware"
    catch {
        TrayTip "Не удалось сохранить аппаратный уровень.", "VolumeStep"
        return
    }
    pendingH := level
    SetTimer FadeTick, 15
    A_TrayMenu.Disable(HardwareCaption(H))
}

Clamp(x) {
    return Max(0, Min(100, x))
}

VolToDb(v) {
    if (v <= 0)
        return DB_FLOOR
    t := (100 - v) / 99
    return DB_MAX + (DB_MIN - DB_MAX) * (t ** CURVE)
}

ExitHandler(*) {
    deviceEvents.Detach()
    hpEvents.Detach()
    sliderEvents.Detach()
    SaveState()
    if loggedIn
        DllCall(pLogout, "Int")
}

; Voicemeeter запускается самостоятельно. Код 1 означает сеанс API без микшера.
ConnectVm() {
    global loggedIn
    Critical
    result := DllCall(pLogin, "Int")
    loggedIn := (result >= 0)
    if (result != 0) {
        RetryVm()
        return
    }
    RestoreMix()
    if hpOnline
        ScheduleOutputCheck()
}

RestoreMix() {
    global curDb, vmMuted
    vmMuted := (V = 0 || sliderMuted)
    curDb := (vmMuted || pendingH) ? DB_FLOOR : VolToDb(V)
    if ApplyGain(curDb)
        SetMute(vmMuted)
    if pendingH
        SetTimer FadeTick, 15
}

PowerEvent(event, *) {
    if (event = 18) { ; PBT_APMRESUMEAUTOMATIC
        SetTimer WatchDevices, -30
        ScheduleOutputCheck()
    }
}

ScheduleOutputCheck(delay := 1000) {
    ; Новое подключение отменяет подтверждение от предыдущего.
    SetTimer ConfirmOutput, 0
    SetTimer CheckOutput, -delay
}

ConfirmOutput() {
    CheckOutput("confirm")
}

; У MME есть активная сессия на устройстве даже во время паузы.
; Core Audio: IAudioSessionManager2 -> IAudioSessionEnumerator -> IAudioSessionControl2.
HasMixerSession(device, mixerPid) {
    ptr := SoundGetInterface("{77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F}", , device)
    if !ptr
        throw Error("Нет доступа к аудиосессиям")
    manager := ComValue(13, ptr, 1)
    ComCall(5, manager, "Ptr*", &enumPtr := 0)
    sessions := ComValue(13, enumPtr, 1)
    ComCall(3, sessions, "Int*", &count := 0)
    loop count {
        ComCall(4, sessions, "Int", A_Index - 1, "Ptr*", &item := 0)
        session := ComValue(13, item, 1)
        ComCall(3, session, "Int*", &state := 0)
        if (state != 1)
            continue
        control := ComObjQuery(session, "{BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D}")
        ComCall(14, control, "UInt*", &pid := 0)
        if (pid = mixerPid)
            return true
    }
    return false
}

; Проверяем только выбранный выход A1. Ошибка чтения не означает обрыв.
CheckOutput(stage := "first") {
    Critical
    pid := ProcessExist("voicemeeter.exe")
    if (!RECOVER_MME || !loggedIn || !hpOnline || !pid)
        return
    try {
        device := SoundGetName(, HP_NAME)
        name := Buffer(2048, 0)
        if DllCall(VM_DIR "\VoicemeeterRemote64.dll\VBVMR_IsParametersDirty", "Int") < 0
            return
        if DllCall(VM_DIR "\VoicemeeterRemote64.dll\VBVMR_GetParameterStringW",
            "AStr", "Bus[0].Device.name", "Ptr", name, "Int") != 0
            return
        if (StrGet(name, "UTF-16") != device)
            return
        active := HasMixerSession(device, pid)
    } catch {
        return
    }
    A_IconTip := active ? "VolumeStep - громкость через Voicemeeter" : "VolumeStep - проверьте выход A1 в Voicemeeter"
    if (active || stage = "verify")
        return
    if (stage = "first") {
        SetTimer ConfirmOutput, -200
        return
    }
    remaining := restartCooldown - (A_TickCount - lastRestart)
    if (remaining > 0)
        SetTimer ConfirmOutput, -remaining
    else
        RestartEngine()
}

RestartEngine() {
    global lastRestart
    Critical
    if !SetVm("Command.Restart", 1)
        return
    lastRestart := A_TickCount
    ScheduleOutputCheck(0)
    SetTimer AfterRestart, -1000
}

AfterRestart() {
    Critical
    if loggedIn {
        RestoreMix()
        CheckOutput("verify")
    }
}

RetryVm() {
    global loggedIn
    if loggedIn {
        DllCall(pLogout, "Int")
        loggedIn := false
    }
    SetTimer ConnectVm, -2000
}

SetVm(name, value) {
    if !loggedIn
        return false
    if DllCall(pSetF, "AStr", name, "Float", value, "Int") != 0 {
        RetryVm()
        return false
    }
    return true
}

ApplyGain(db) {
    for i in BUS_LIST {
        if !SetVm("Bus[" i "].Gain", db)
            return false
    }
    return true
}

SetMute(flag) {
    for i in BUS_LIST {
        if !SetVm("Bus[" i "].Mute", flag ? 1 : 0)
            return false
    }
    return true
}

; Плавное движение усиления к нужному значению. Отключение звука включается после затухания.
FadeTick() {
    global curDb, vmMuted, H, pendingH
    Critical
    if !loggedIn {
        SetTimer FadeTick, 0
        return
    }
    wantMute := (V = 0 || sliderMuted)
    want := (wantMute || pendingH) ? DB_FLOOR : VolToDb(V)

    if (!wantMute && vmMuted) {
        if SetMute(false)
            vmMuted := false
        else
            return
    }

    diff := want - curDb
    if (Abs(diff) > 0.01) {
        nxt := curDb + (diff > 0 ? Min(FADE_STEP, diff) : Max(-FADE_STEP, diff))
        if ApplyGain(nxt)
            curDb := nxt
        return
    }

    if pendingH {
        Critical
        A_TrayMenu.Rename(HardwareCaption(H), HardwareCaption(pendingH))
        H := pendingH
        pendingH := 0
        HpSet()
        A_TrayMenu.Enable(HardwareCaption(H))
        return
    }
    if (wantMute && !vmMuted) {
        if SetMute(true)
            vmMuted := true
    }
    SetTimer FadeTick, 0
}

; Закрепить аппаратный уровень наушников в Windows
HpSet() {
    global lastSet
    try SoundSetVolume(H, , HP_NAME)
    lastSet := A_TickCount
}

EnsureHardware() {
    try {
        if (Abs(SoundGetVolume(, HP_NAME) - H) > 0.6)
            HpSet()
    }
}

ScheduleSave() {
    SetTimer SaveState, -500
}

SaveState() {
    try IniWrite (pendingH ? pendingH : H), STATE_FILE, "state", "hardware"
    try IniWrite V, STATE_FILE, "state", "volume"
    try IniWrite Integer(sliderMuted), STATE_FILE, "state", "mute"
}

; Ползунок виртуального входа Windows управляет шиной независимо от уровня UGREEN.
WriteSlider() {
    global sliderReady
    try {
        SoundSetVolume V, , VM_INPUT
        SoundSetMute sliderMuted, , VM_INPUT
        sliderReady := true
    } catch {
        sliderReady := false
    }
}

ReadSlider() {
    global V, sliderMuted, sliderReady
    Critical
    if !sliderReady {
        WriteSlider()
        return
    }
    try {
        level := Round(SoundGetVolume(, VM_INPUT))
        muted := SoundGetMute(, VM_INPUT)
    } catch {
        sliderReady := false
        return
    }
    if (level = V && muted = sliderMuted)
        return
    V := level
    sliderMuted := muted
    SetTimer FadeTick, 15
    ScheduleSave()
}

ChangeVolume(delta) {
    global V, sliderMuted
    Critical
    ReadSlider()
    V := Clamp(V + delta)
    sliderMuted := false
    SetTimer FadeTick, 15
    WriteSlider()
    EnsureHardware()
    ScheduleSave()
    ShowOsd(V)
}

; Кнопки наушников сдвигают уровень наушников в Windows от H.
; Малый сдвиг задаёт только направление. ChangeVolume сам восстанавливает H.
; Большой сдвиг = внешнее событие (смартфон, переподключение): тихо возвращаем H.
CheckWindowsVolume() {
    global lastSet, hpOnline
    Critical
    if pendingH
        return
    try
        cur := SoundGetVolume(, HP_NAME)
    catch {
        if hpOnline {
            hpOnline := false
            ScheduleOutputCheck(0)
        }
        return
    }
    if !hpOnline {
        hpOnline := true
        HpSet()
        ScheduleOutputCheck(1)
        return
    }
    delta := cur - H
    if (Abs(delta) < 0.6) {
        ; Возврат на H подтверждён, можно принять следующее нажатие без паузы.
        lastSet := 0
        return
    }
    if (lastSet && A_TickCount - lastSet < 700) {
        SetTimer CheckWindowsVolume, -700
        return
    }
    if (Abs(delta) <= BIG_JUMP) {
        ChangeVolume(delta > 0 ? KEY_STEP : -KEY_STEP)
        return
    }
    HpSet()
}

ShowCurrentVolume(*) {
    Critical
    ShowOsd(V)
}

ShowOsd(level) {
    label.Value := sliderMuted ? "Без звука" : "Громкость: " level
    MonitorGetWorkArea MonitorGetPrimary(), &left, &top, &right, &bottom
    WinGetPos , , &width, &height, osd.Hwnd
    x := left + Max(0, (right - left - width) // 2)
    ; Оставляем снизу место для системной панели яркости.
    y := Max(top, bottom - height - Round(68 * A_ScreenDPI / 96))

    ; HWND_TOPMOST; SWP_NOSIZE | SWP_NOACTIVATE | SWP_SHOWWINDOW.
    if !DllCall("SetWindowPos", "Ptr", osd.Hwnd, "Ptr", -1,
        "Int", x, "Int", y, "Int", 0, "Int", 0, "UInt", 0x51)
        throw OSError()
    SetTimer HideOsd, -1200
}

HideOsd() {
    osd.Hide()
}

Volume_Up::ChangeVolume(KEY_STEP)
Volume_Down::ChangeVolume(-KEY_STEP)
