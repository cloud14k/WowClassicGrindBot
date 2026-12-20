# -*- coding: utf-8 -*-
"""
魔兽世界 - 自动建号脚本（v4 完整版）
======================================
核心流程：
  选择 PvP、部落兽人和法师 -> 填写两个随机名 -> 绿勾时提交一次
  本轮结束后 -> 返回角色列表 -> 登出 -> 重新登录 -> 开始下一轮

验证图标（次名字框右侧, 原始坐标约 1345,49）：
  绿色对勾 = 名字可用; 红色叉叉 = 名字不可用需更换

用法：
  python wow_bot.py                    # 正式运行
  python wow_bot.py --dry-run          # 只检测不操作
  python wow_bot.py --diagnose         # 保存当前游戏画面及识别结果后退出
  python wow_bot.py --duration 300     # 限时(秒)
  python wow_bot.py --keyword 魔兽世界  # 窗口标题

停止：Ctrl + C
风险提示：游戏自动化可能违反游戏规则，请自行评估账号风险。
"""

import argparse
import ctypes
import os
import random
import time
from ctypes import wintypes
from datetime import datetime

import cv2
import numpy as np
import pyautogui
pyautogui.FAILSAFE = False  # Disabled at the user's request.
import pyperclip

# ---------- 配置 ----------
BASE = os.path.dirname(os.path.abspath(__file__))
def T(n): return os.path.join(BASE, n)

TPL_OK        = [T("tpl_ok_balance_current.png"), T("tpl_ok_v4.png"), T("tpl_ok2.png"), T("tpl_ok_1936.png")]  # 阵营弹窗确定按钮(当前界面模板优先)
TPL_FACTION_LIMIT = [T("tpl_faction_limit.png")]  # 禁止同一PvP规则集混合阵营的明确提示
TPL_FACTION_BALANCE = [T("tpl_faction_balance.png")]  # 当前阵营人口失衡，规则集暂不允许选择该阵营
TPL_RECONNECT = [T("tpl_reconnect.png")]
TPL_DISCONNECT= [T("tpl_disconnect_ok.png")]                  # 掉线弹窗"确定"按钮(已从服务器断开)
TPL_PVP       = [T("tpl_pvp_card.png")]                     # PvP卡片(规则集界面专属标志，真界面1.00/其他0.42)
TPL_SELECT    = [T("tpl_select_btn.png")]
TPL_BACK      = [T("tpl_back.png")]
TPL_LOGOUT    = [T("tpl_logout.png")]
TPL_LOGIN_MARKER = [T("tpl_enter_game.png")]  # 登录页的“创建账号”按钮，仅用于识别
TPL_GREEN     = [T("tpl_greencheck.png")]                   # 绿勾(名字通过)
TPL_RED       = [T("tpl_redx.png")]                         # 红叉(名字不通过)
TPL_FINISH_ACTIVE = [T("tpl_finish_red.png")]  # red/active Finish state; grey means processing
TPL_CUSTOMLOOK = [T("tpl_customlook.png"), T("tpl_customlook2.png")]  # 选职业页右下角自定外观按钮
TPL_NAME_PANEL = [T("tpl_top.png")]  # Name-entry frame guard; prevents false creation-screen matches.
TPL_CREATE_CHAR = [T("tpl_create_role.png")]

# 固定点击坐标（原始截图坐标系, pyautogui 点击也是这个系, 已验证）
NAME_FIELD_CLICK = (470, 55)     # 1280x800布局主名字框中心(点后用Tab切换)
MAGE_ICON        = (642, 590)    # 按 1920×1080 实际截图校准后换算到 1280×800
TRIBE_ORC        = (258, 164)    # 按 1920×1080 实际截图校准后换算到 1280×800

MATCH_THRESHOLD = 0.75
LOOP_INTERVAL = 0.4
ATTEMPT_TIMEOUT = 15.0
RELOGIN_TIMEOUT = 30.0
SCALES = [0.92, 1.0, 1.08]
NATIVE_SCALES = (0.64, 0.70, 0.76, 0.8, 0.9, 1.0, 1.08, 1.2, 1.33, 1.5)

# 随机名字部件（组合后 <= 6 字）
NAME_A = ['慕容', '上官', '轩辕', '独孤', '南宫', '西门', '东方', '北堂',
          '段', '叶', '唐', '萧', '楚', '秦', '洛', '凌', '风', '夜',
          '白', '墨', '影', '血', '战', '狂', '孤', '寒', '烈', '暗',
          '暴风', '雷霆', '狂啸', '惊鸿', '踏雪', '流云', '追风', '灭世']
NAME_B = ['无痕', '寂寞', '孤星', '追风', '残月', '傲天', '寒霜', '烈焰',
          '狂战', '无双', '天下', '至尊', '弑神', '灭世', '星辰', '晓月',
          '如风', '之影', '之殇', '断魂', '惊鸿', '踏雪', '流云', '殇',
          '之怒', '之刃', '狂啸', '风云', '苍狼', '战神']


def random_name():
    for _ in range(20):
        n = random.choice(NAME_A) + random.choice(NAME_B)
        if len(n) <= 6:
            return n
    return random.choice(NAME_B)[:6]


# ---------- Windows API ----------
u = ctypes.WinDLL("user32", use_last_error=True)
gdi = ctypes.WinDLL("gdi32", use_last_error=True)

class BITMAPINFOHEADER(ctypes.Structure):
    _fields_ = [("biSize", wintypes.DWORD), ("biWidth", wintypes.LONG),
        ("biHeight", wintypes.LONG), ("biPlanes", wintypes.WORD),
        ("biBitCount", wintypes.WORD), ("biCompression", wintypes.DWORD),
        ("biSizeImage", wintypes.DWORD), ("biXPelsPerMeter", wintypes.LONG),
        ("biYPelsPerMeter", wintypes.LONG), ("biClrUsed", wintypes.DWORD),
        ("biClrImportant", wintypes.DWORD)]


def find_game_window(keyword):
    found = []
    Proc = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    def cb(hwnd, lp):
        if u.IsWindowVisible(hwnd):
            n = u.GetWindowTextLengthW(hwnd)
            if n:
                b = ctypes.create_unicode_buffer(n + 1)
                u.GetWindowTextW(hwnd, b, n + 1)
                if keyword.lower() in b.value.lower():
                    found.append((hwnd, b.value))
        return True
    u.EnumWindows(Proc(cb), 0)
    return found[0] if found else (None, None)


REF_W, REF_H = 1920, 1080
CURRENT_W, CURRENT_H = 1920, 1080  # updated from GetWindowRect at runtime

def activate_window(hwnd):
    u.ShowWindow(hwnd, 9)
    # Preserve the current game-window size.
    u.SetForegroundWindow(hwnd)


def grab_window(hwnd):
    r = wintypes.RECT(); u.GetWindowRect(hwnd, ctypes.byref(r))
    w, h = r.right - r.left, r.bottom - r.top
    if w <= 0 or h <= 0:
        return None, r.left, r.top, w, h
    hdc = u.GetWindowDC(hwnd)
    memdc = gdi.CreateCompatibleDC(hdc)
    bmp = gdi.CreateCompatibleBitmap(hdc, w, h)
    gdi.SelectObject(memdc, bmp)
    u.PrintWindow(hwnd, memdc, 2)
    bi = BITMAPINFOHEADER(); bi.biSize = ctypes.sizeof(bi)
    bi.biWidth, bi.biHeight = w, -h; bi.biPlanes, bi.biBitCount, bi.biCompression = 1, 32, 0
    buf = ctypes.create_string_buffer(w * h * 4)
    gdi.GetDIBits(memdc, bmp, 0, h, buf, ctypes.byref(bi), 0)
    img = np.frombuffer(buf, dtype=np.uint8).reshape((h, w, 4))
    img = cv2.cvtColor(img, cv2.COLOR_BGRA2BGR)
    gdi.DeleteObject(bmp); gdi.DeleteDC(memdc); u.ReleaseDC(hwnd, hdc)
    return img, r.left, r.top, w, h


def find_template_region(screen, templates, threshold, box_ref, extra_scales=(), template_crop=None):
    """Fast template match inside a UI region measured on the 1280x800 layout."""
    sh, sw = screen.shape[:2]
    sx, sy = sw / 1280.0, sh / 800.0
    x1, y1, x2, y2 = map(int, (box_ref[0] * sx, box_ref[1] * sy, box_ref[2] * sx, box_ref[3] * sy))
    x1, y1 = max(0, x1), max(0, y1)
    x2, y2 = min(sw, x2), min(sh, y2)
    roi = screen[y1:y2, x1:x2]
    best = (None, None, 0.0)
    base = min(sx, sy)
    scales = sorted({round(base * f, 3) for f in SCALES}.union(extra_scales))
    for path in templates:
        try:
            data = np.fromfile(path, dtype=np.uint8)
            tpl = cv2.imdecode(data, cv2.IMREAD_COLOR) if data.size else None
        except (OSError, cv2.error):
            tpl = None
        if tpl is None:
            continue
        if template_crop is not None:
            tx1, ty1, tx2, ty2 = template_crop
            tpl = tpl[ty1:ty2, tx1:tx2]
        if not tpl.size:
            continue
        for scale in scales:
            resized = cv2.resize(tpl, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA if scale < 1 else cv2.INTER_CUBIC) if scale != 1.0 else tpl
            th, tw = resized.shape[:2]
            if th > roi.shape[0] or tw > roi.shape[1]:
                continue
            result = cv2.matchTemplate(roi, resized, cv2.TM_CCOEFF_NORMED)
            _, score, _, loc = cv2.minMaxLoc(result)
            if score > best[2]:
                best = (x1 + loc[0] + tw // 2, y1 + loc[1] + th // 2, score)
    return best if best[2] >= threshold else (None, None, best[2])


def ui_scales(screen):
    h, w = screen.shape[:2]
    fits = (min(w / 1280, h / 800), min(w / REF_W, h / REF_H), 1.0)
    return {round(fit * factor, 3) for fit in fits for factor in (0.90, 0.95, 1.0, 1.05, 1.10)} | set(NATIVE_SCALES)


def find_ruleset_select(screen):
    return find_template_region(screen, TPL_SELECT, 0.82, (825, 580, 1280, 800),
                                ui_scales(screen), template_crop=(64, 18, 128, 47))


def find_create_character(screen):
    return find_template_region(screen, TPL_CREATE_CHAR, 0.82, (0, 140, 1280, 800),
                                ui_scales(screen), template_crop=(67, 9, 145, 33))


def find_customize(screen):
    required_score = 0.82
    region = (760, 500, 1280, 800)
    crop = (59, 15, 163, 47)
    x, y, score = find_template_region(screen, TPL_CUSTOMLOOK, 0.69, region,
                                        ui_scales(screen), template_crop=crop)
    if score >= required_score:
        return x, y, score
    if x is None:
        return None, None, score

    # 字形对缩放很敏感，在初次匹配附近细查，避免降阈值误点其他红色按钮。
    h, w = screen.shape[:2]
    ref_x, ref_y = x * 1280 / w, y * 800 / h
    nearby = (max(region[0], ref_x - 125), max(region[1], ref_y - 55),
              min(region[2], ref_x + 125), min(region[3], ref_y + 55))
    bases = (min(w / 1280, h / 800), min(w / REF_W, h / REF_H), 1.0)
    finer = {round(base * (1 + step * 0.005), 3) for base in bases for step in range(-6, 7)}
    fine_x, fine_y, fine_score = find_template_region(screen, TPL_CUSTOMLOOK, required_score, nearby,
                                                       finer, template_crop=crop)
    return fine_x, fine_y, max(score, fine_score)


def find_name_validation(screen):
    area = (820, 0, 1150, 120)
    return (find_template_region(screen, TPL_GREEN, 0.73, area, NATIVE_SCALES),
            find_template_region(screen, TPL_RED, 0.73, area, NATIVE_SCALES))


def find_finish(screen):
    return find_template_region(screen, TPL_FINISH_ACTIVE, 0.78, (760, 560, 1280, 800), ui_scales(screen))


def ruleset_select_fallback(screen, prefer_red=True):
    """在已确认的规则集页面内定位右下角的红色按钮。"""
    h, w = screen.shape[:2]
    x0, y0 = int(w * 0.72), int(h * 0.83)
    roi = screen[y0:int(h * 0.995), x0:int(w * 0.99)]
    if prefer_red and roi.size:
        hsv = cv2.cvtColor(roi, cv2.COLOR_BGR2HSV)
        red = cv2.inRange(hsv, (0, 115, 30), (14, 255, 255))
        red |= cv2.inRange(hsv, (170, 115, 30), (179, 255, 255))
        red = cv2.morphologyEx(red, cv2.MORPH_CLOSE, np.ones((3, 7), dtype=np.uint8))
        _, _, stats, _ = cv2.connectedComponentsWithStats(red)
        candidates = [(x, y, bw, bh, area) for x, y, bw, bh, area in stats[1:]
                      if 0.075 * w <= bw <= 0.24 * w and 0.017 * h <= bh <= 0.085 * h
                      and bw >= 2 * bh and area >= 0.43 * bw * bh]
        if candidates:
            x, y, bw, bh, _ = max(candidates, key=lambda region: region[4])
            return x0 + x + bw // 2, y0 + y + bh // 2, "红色按钮"

    # 大窗口沿用旧版规则集按钮位置，小窗口用现有 1280×800 界面的右下按钮位置。
    if w <= 1440:
        return round(1108 * w / 1280), round(740 * h / 800), "小窗口坐标"
    return round(1780 * w / REF_W), round(1040 * h / REF_H), "大窗口坐标"


def find_pvp_card(screen):
    # 只匹配卡片中的 PvP 字样和徽记，避开会随鼠标悬停变化的卡片边框。
    card = find_template_region(screen, TPL_PVP, 0.72, (100, 100, 1180, 680),
                                ui_scales(screen), template_crop=(45, 38, 126, 156))
    if card[2] >= 0.84 or (card[0] is not None and find_ruleset_select(screen)[0] is not None):
        return card
    return None, None, card[2]


def has_name_entry_panel(screen):
    """Require the characteristic top name-entry frame before typing or submitting names."""
    h, w = screen.shape[:2]
    try:
        data = np.fromfile(TPL_NAME_PANEL[0], dtype=np.uint8)
        tpl = cv2.imdecode(data, cv2.IMREAD_COLOR) if data.size else None
    except (OSError, cv2.error):
        tpl = None
    if tpl is None:
        return False

    th, tw = tpl.shape[:2]
    fit = min(w / REF_W, h / REF_H)
    scales = sorted(set(round(max(0.45, x), 3) for x in
                        [fit * 0.92, fit, fit * 1.08, 0.9, 1.0, 1.1]))
    top_src = tpl[0:14, 8:-8]
    bottom_src = tpl[-14:, 8:-8]
    title_src = tpl[16:35, 368:411]  # 顶部居中的“姓名”，不受输入框内容变化影响
    title_region = screen[:int(0.09 * h), int(0.43 * w):int(0.57 * w)]
    for scale in sorted(set(scales) | ui_scales(screen)):
        title = cv2.resize(title_src, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
        if title.shape[0] <= title_region.shape[0] and title.shape[1] <= title_region.shape[1]:
            result = cv2.matchTemplate(title_region, title, cv2.TM_CCOEFF_NORMED)
            if cv2.minMaxLoc(result)[1] >= 0.84:
                return True
    for scale in scales:
        top = cv2.resize(top_src, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
        bottom = cv2.resize(bottom_src, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA)
        if top.shape[1] >= w or bottom.shape[1] >= w:
            continue
        expected_x = max(0, (w - top.shape[1]) // 2)
        x0 = max(0, expected_x - 35)
        x1 = min(w, expected_x + top.shape[1] + 35)

        top_region = screen[0:min(h, top.shape[0] + 20), x0:x1]
        bottom_y = max(0, int(th * scale) - 20)
        bottom_region = screen[bottom_y:min(h, bottom_y + bottom.shape[0] + 40), x0:x1]
        if (top_region.shape[0] < top.shape[0] or top_region.shape[1] < top.shape[1]
                or bottom_region.shape[0] < bottom.shape[0]
                or bottom_region.shape[1] < bottom.shape[1]):
            continue
        top_res = cv2.matchTemplate(top_region, top, cv2.TM_CCOEFF_NORMED)
        bottom_res = cv2.matchTemplate(bottom_region, bottom, cv2.TM_CCOEFF_NORMED)
        _, top_score, _, top_loc = cv2.minMaxLoc(top_res)
        _, bottom_score, _, bottom_loc = cv2.minMaxLoc(bottom_res)
        if top_score >= 0.80 and bottom_score >= 0.80 and abs(top_loc[0] - bottom_loc[0]) <= 12:
            return True
    return False

def click(x, y, hold=0.12):
    """游戏需要用 mouseDown/Up 显式点击才响应。"""
    pyautogui.moveTo(int(x), int(y)); time.sleep(0.12)
    pyautogui.mouseDown(); time.sleep(hold); pyautogui.mouseUp()

def click_ui1280(x, y, left=0, top=0, hold=0.12):
    """Click coordinates measured from the current 1280x800 game layout."""
    click(left + x * CURRENT_W / 1280, top + y * CURRENT_H / 800, hold)


def is_center(match):
    """校验匹配点在屏幕中央横条内(x≈960，y在240~750)。
    窗口尺寸会在1280x800/1936x1100间变化，故只校验横向居中(排除x≈500/1800的边缘误匹配)，
    纵向范围放宽以兼容两种尺寸下的按钮位置。"""
    x, y = match[0], match[1]
    return x is not None and abs(x - CURRENT_W / 2) <= 140 * CURRENT_W / REF_W and (240 * CURRENT_H / REF_H <= y <= 750 * CURRENT_H / REF_H)


def fill_two_names(name1, name2, left=0, top=0):
    """点主名字框填name1, Tab切换到次框填name2。"""
    click_ui1280(NAME_FIELD_CLICK[0], NAME_FIELD_CLICK[1], left, top)
    time.sleep(0.25)
    pyautogui.hotkey("ctrl", "a"); time.sleep(0.1)
    pyperclip.copy(name1)
    pyautogui.hotkey("ctrl", "v"); time.sleep(0.35)
    pyautogui.press("tab"); time.sleep(0.25)
    pyautogui.hotkey("ctrl", "a"); time.sleep(0.1)
    pyperclip.copy(name2)
    pyautogui.hotkey("ctrl", "v"); time.sleep(0.4)


def log(msg):
    print(f"[{datetime.now().strftime('%H:%M:%S')}] {msg}", flush=True)


def diagnose_window(hwnd):
    screen, _, _, w, h = grab_window(hwnd)
    if screen is None or w < 100 or h < 100 or not np.any(screen):
        log("没有抓到有效的游戏画面。请把游戏窗口恢复到正常大小并保持可见，再运行诊断。")
        return

    directory = T("界面诊断")
    os.makedirs(directory, exist_ok=True)
    image_path = os.path.join(directory, "游戏画面.png")
    report_path = os.path.join(directory, "识别结果.txt")
    encoded, png = cv2.imencode(".png", screen)
    if not encoded:
        log("游戏画面无法保存。")
        return
    png.tofile(image_path)
    log(f"已保存游戏画面：{image_path}")

    named = has_name_entry_panel(screen)
    rows = [("PvP 卡片", find_pvp_card(screen)), ("PvP 选择按钮", find_ruleset_select(screen)),
            ("创建角色", find_create_character(screen)), ("自定外观", find_customize(screen))]
    if named:
        green, red = find_name_validation(screen)
        rows.extend((("姓名绿勾", green), ("姓名红叉", red), ("完成按钮", find_finish(screen))))

    lines = [f"窗口截图尺寸：{w}×{h}", f"姓名输入页：{'已识别' if named else '未识别'}"]
    for label, (x, y, score) in rows:
        status = f"已匹配，窗口内坐标 ({x}, {y})" if x is not None else "未匹配"
        lines.append(f"{label}：{status}，最高分 {score:.2f}")
    with open(report_path, "w", encoding="utf-8") as report:
        report.write("\n".join(lines) + "\n")
    for line in lines:
        log(line)
    log(f"已保存识别结果：{report_path}")


def main():
    global CURRENT_W, CURRENT_H
    parser = argparse.ArgumentParser(description="魔兽世界自动建号")
    parser.add_argument("--dry-run", action="store_true", help="只检测不操作")
    parser.add_argument("--diagnose", action="store_true", help="保存当前游戏窗口和识别结果，不点击")
    parser.add_argument("--duration", type=float, default=None, help="运行N秒后停止")
    parser.add_argument("--keyword", default="魔兽世界", help="窗口标题关键字")
    parser.add_argument("--threshold", type=float, default=MATCH_THRESHOLD, help="匹配阈值")
    args = parser.parse_args()

    hwnd, title = find_game_window(args.keyword)
    if not hwnd:
        log(f"错误：未找到标题含「{args.keyword}」的窗口")
        return
    log(f"找到游戏窗口：{title}")
    if args.diagnose:
        try:
            diagnose_window(hwnd)
        except OSError as exc:
            log(f"保存诊断文件失败：{exc}")
        return
    log("每轮只尝试创建一次。成功或失败后退出登录，再开始下一轮。")
    if not args.dry_run:
        time.sleep(2)
        activate_window(hwnd)

    clock = time.monotonic
    stop_at = clock() + args.duration if args.duration is not None else float("inf")
    attempt = None
    attempt_deadline = 0.0
    relogin = None
    relogin_deadline = 0.0
    backed_out_of = None
    login_action = None
    last_notice = None
    unknown_size = None
    pvp_attempts = 0
    submitted = 0
    completed_rounds = 0

    def notice(message):
        nonlocal last_notice
        if last_notice != message:
            log(message)
            last_notice = message

    def input_action(message, action):
        if args.dry_run:
            notice(f"【测试】{message}")
            return False
        if clock() >= stop_at:
            return False
        log(message)
        activate_window(hwnd)
        action()
        return True

    def click_match(match, message):
        return input_action(message, lambda: click(left + match[0], top + match[1]))

    def begin_relogin(reason, phase="leave"):
        nonlocal attempt, relogin, relogin_deadline, backed_out_of, login_action
        attempt = None
        relogin = phase
        relogin_deadline = clock() + RELOGIN_TIMEOUT
        backed_out_of = None
        login_action = None
        log(f"{reason}，本轮结束，准备重新登录。")

    try:
        while clock() < stop_at:
            if relogin and clock() >= relogin_deadline:
                log("重新登录超时。请检查游戏当前界面或是否需要手动填写密码。")
                break
            if not u.IsWindow(hwnd):
                hwnd, title = find_game_window(args.keyword)
                if not hwnd:
                    notice("游戏窗口已关闭，等待窗口重新出现。")
                    time.sleep(LOOP_INTERVAL)
                    continue
                notice(f"已重新找到游戏窗口：{title}")

            screen, left, top, CURRENT_W, CURRENT_H = grab_window(hwnd)
            if screen is None:
                time.sleep(LOOP_INTERVAL)
                continue

            name_panel = has_name_entry_panel(screen)
            ok = find_template_region(screen, TPL_OK, 0.78, (440, 390, 850, 500))
            balance = find_template_region(screen, TPL_FACTION_BALANCE, 0.40, (250, 300, 1030, 500))
            faction_limit = find_template_region(screen, TPL_FACTION_LIMIT, 0.90, (250, 300, 1030, 500))
            disconnect = (None, None, 0.0)
            if not name_panel and balance[0] is None and faction_limit[0] is None:
                disconnect = find_template_region(screen, TPL_DISCONNECT, 0.87, (400, 300, 880, 555), NATIVE_SCALES)
            if is_center(disconnect) and disconnect[2] > ok[2]:
                if click_match(disconnect, "确认掉线提示"):
                    if relogin != "login":
                        begin_relogin("已与服务器断开", "login")
                    time.sleep(1.5)
                else:
                    time.sleep(LOOP_INTERVAL)
                continue
            if is_center(ok):
                if balance[0] is not None:
                    reason = "阵营人口限制"
                elif faction_limit[0] is not None:
                    reason = "阵营限制"
                else:
                    reason = "确认弹窗"
                if click_match(ok, f"关闭{reason}"):
                    if not relogin:
                        begin_relogin(reason)
                    time.sleep(1.2)
                else:
                    time.sleep(LOOP_INTERVAL)
                continue

            reconnect = login_marker = logout = create_char = pvp = class_look = (None, None, 0.0)
            if not name_panel:
                pvp = find_pvp_card(screen)
                if pvp[0] is None:
                    reconnect = find_template_region(screen, TPL_RECONNECT, max(0.80, args.threshold), (420, 265, 860, 555), NATIVE_SCALES)
                    if not is_center(reconnect):
                        reconnect = (None, None, reconnect[2])
                    if relogin and reconnect[0] is None:
                        login_marker = find_template_region(screen, TPL_LOGIN_MARKER, 0.86, (0, 320, 1280, 800), NATIVE_SCALES)
                if pvp[0] is None and reconnect[0] is None and login_marker[0] is None and relogin != "login":
                    class_look = find_customize(screen)
                    if class_look[0] is None:
                        create_char = find_create_character(screen)
                        logout = find_template_region(screen, TPL_LOGOUT, 0.85, (0, 620, 1280, 800), NATIVE_SCALES)

            if reconnect[0] is not None or login_marker[0] is not None:
                if reconnect[0] is not None and login_action != "reconnect":
                    if click_match(reconnect, "点击重新连接"):
                        if not relogin:
                            begin_relogin("检测到重新连接界面", "login")
                        relogin = "resume"
                        login_action = "reconnect"
                        time.sleep(2.5)
                elif login_marker[0] is not None and login_action is None:
                    if input_action("在登录界面按回车提交已有登录信息", lambda: pyautogui.press("enter")):
                        relogin = "resume"
                        login_action = "enter"
                        time.sleep(2.5)
                time.sleep(LOOP_INTERVAL)
                continue

            if relogin == "login":
                if pvp[0] is not None:
                    # 登录画面可能一闪而过。出现新的规则集选择页也能确认已进入会话。
                    relogin = "resume"
                else:
                    time.sleep(LOOP_INTERVAL)
                    continue

            page = None
            if name_panel:
                page = "名称与外观"
            elif pvp[0] is not None:
                page = "规则集"
            elif class_look[0] is not None:
                page = "种族与职业"
            if name_panel or page == "种族与职业" or create_char[0] is not None:
                pvp_attempts = 0
                unknown_size = None

            if relogin == "resume":
                if page or create_char[0] is not None:
                    completed_rounds += 1
                    log("重新登录成功，开始下一轮。")
                    relogin = None
                    login_action = None
                else:
                    time.sleep(LOOP_INTERVAL)
                    continue

            if attempt is not None:
                if attempt == "submitted" and (create_char[0] is not None or logout[0] is not None):
                    begin_relogin("提交后已回到角色列表")
                elif clock() >= attempt_deadline:
                    begin_relogin("等待创建结果超时" if attempt == "submitted" else "名称验证超时")

            if relogin == "leave":
                if page is None and logout[0] is not None:
                    if click_match(logout, "点击登出，返回登录界面"):
                        relogin = "login"
                        time.sleep(1.5)
                elif page and page != backed_out_of:
                    back = find_template_region(screen, TPL_BACK, 0.77, (0, 650, 440, 800), NATIVE_SCALES)
                    if back[0] is not None:
                        moved = click_match(back, f"退出{page}界面")
                    else:
                        moved = input_action(f"按 Esc 退出{page}界面", lambda: pyautogui.press("esc"))
                    if moved:
                        backed_out_of = page
                        time.sleep(1.0)
                time.sleep(LOOP_INTERVAL)
                continue

            if attempt == "submitted":
                # 等弹窗、角色列表、掉线或超时。完成按钮重新变红也不能再次提交。
                time.sleep(LOOP_INTERVAL)
                continue

            if name_panel:
                green, red = find_name_validation(screen)
                name_valid = green[0] is not None and (red[0] is None or green[2] >= red[2])
                finish = (None, None, 0.0)
                if name_valid:
                    finish = find_finish(screen)
                if name_valid and finish[0] is not None:
                    if click_match(finish, f"姓名已通过，提交创建申请（第 {submitted + 1} 次）"):
                        submitted += 1
                        attempt = "submitted"
                        attempt_deadline = clock() + ATTEMPT_TIMEOUT
                elif red[0] is not None and not name_valid and attempt == "names":
                    begin_relogin("名称未通过验证")
                elif attempt is None:
                    n1, n2 = random_name(), random_name()
                    if input_action("识别到姓名页，填写两个随机姓名", lambda: fill_two_names(n1, n2, left, top)):
                        attempt = "names"
                        attempt_deadline = clock() + ATTEMPT_TIMEOUT
                elif name_valid:
                    notice("姓名已通过，等待「完成」按钮可点。")
                else:
                    notice("姓名已填写，等待游戏返回验证结果。")
                time.sleep(LOOP_INTERVAL)
                continue

            if attempt is not None:
                time.sleep(LOOP_INTERVAL)
                continue

            if pvp[0] is not None:
                unknown_size = None
                if pvp_attempts >= 2:
                    notice("两次点击后仍在 PvP 选择页，暂停自动点击。可手动点一次右下角「选择」，进入下一页后脚本会继续。")
                elif click_match(pvp, f"识别到 PvP 卡片（{pvp[2]:.2f}），点击卡片"):
                    pvp_attempts += 1
                    updated = None
                    for _ in range(4):
                        time.sleep(0.35)
                        latest, latest_left, latest_top, _, _ = grab_window(hwnd)
                        if latest is None:
                            continue
                        updated = latest
                        button_left, button_top = latest_left, latest_top
                        select = find_ruleset_select(updated)
                        if select[0] is not None and clock() < stop_at:
                            click(button_left + select[0], button_top + select[1])
                            log("已点击 PvP 界面的选择按钮。")
                            break
                    else:
                        if updated is not None and clock() < stop_at and find_pvp_card(updated)[0] is not None:
                            x, y, method = ruleset_select_fallback(updated, prefer_red=pvp_attempts == 1)
                            if clock() < stop_at:
                                click(button_left + x, button_top + y)
                                log(f"未匹配到选择按钮文字，已按{method}点击右下角（窗口 {updated.shape[1]}×{updated.shape[0]}）。")
                    time.sleep(2.0)
            elif page == "种族与职业":
                def select_character():
                    click_ui1280(*TRIBE_ORC, left, top)
                    time.sleep(0.6)
                    click_ui1280(*MAGE_ICON, left, top)
                    time.sleep(0.5)
                    updated, button_left, button_top, _, _ = grab_window(hwnd)
                    if updated is not None and not has_name_entry_panel(updated):
                        customize = find_customize(updated)
                        if customize[0] is not None and clock() < stop_at:
                            click(button_left + customize[0], button_top + customize[1])
                            log("已点击「自定外观」。")
                        else:
                            notice("已选择种族和职业，等待「自定外观」按钮。")

                if input_action("识别到种族职业页，选择部落兽人和法师", select_character):
                    time.sleep(1.5)
            elif create_char[0] is not None:
                if click_match(create_char, "识别到角色列表，点击「创建角色」"):
                    time.sleep(1.5)
            else:
                size = (CURRENT_W, CURRENT_H)
                if size != unknown_size:
                    notice(f"等待可识别的界面（窗口 {CURRENT_W}×{CURRENT_H}，PvP {pvp[2]:.2f}，"
                           f"创建角色 {create_char[2]:.2f}，自定外观 {class_look[2]:.2f}）。")
                    unknown_size = size
            time.sleep(LOOP_INTERVAL)
        else:
            log("达到设定时长，停止。")
    except KeyboardInterrupt:
        log("已停止。")
    finally:
        log(f"统计：提交 {submitted} 次，完成重新登录 {completed_rounds} 轮。")


if __name__ == "__main__":
    main()
