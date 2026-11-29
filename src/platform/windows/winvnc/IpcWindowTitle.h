#ifndef __IPC_WINDOW_TITLE_H__
#define __IPC_WINDOW_TITLE_H__

/*
 * IPC 窗口标题：服务端创建一个隐藏窗口，命令行（-connect / -disconnect）
 * 用 FindWindow 按这个标题找到它，做进程间控制。
 *
 * 为什么放头文件里共享一个常量，而不是两处各写一份字面量：
 *   两处字面量「看起来一样」不代表永远一致——改一处漏一处，FindWindow
 *   就静默找不到窗口，命令行控制失效，而且编译器、测试都发现不了。
 *   放到 constexpr 里，两处 include 同一个定义，物理上不可能不一致。
 *
 * 注意编码：这个字符串走 Win32 A 版 API（FindWindowA / SetWindowTextA），
 * 会被当系统 ANSI 代码页（简体中文 Windows = GBK）解释。纯 ASCII 字符
 * 在所有代码页下都一样，所以这里安全；若以后加非 ASCII 字符要重新评估。
 */
namespace winvnc {

constexpr const char* kIpcWindowTitle = "TuPigVNC::IPC_Interface";

}  // namespace winvnc

#endif  // __IPC_WINDOW_TITLE_H__
