/* 
 * Copyright 2018 Pierre Ossman for Cendio AB
 *    
 * This is free software; you can redistribute it and/or modify
 * it under the terms of the GNU General Public License as published by
 * the Free Software Foundation; either version 2 of the License, or
 * (at your option) any later version.
 * 
 * This software is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
 * GNU General Public License for more details.
 * 
 * You should have received a copy of the GNU General Public License
 * along with this software; if not, write to the Free Software
 * Foundation, Inc., 59 Temple Place - Suite 330, Boston, MA  02111-1307,
 * USA.
 */

#include <config.h>

#include <dirent.h>
#include <errno.h>
#include <fcntl.h>
#include <grp.h>
#include <limits.h>
#include <pwd.h>
#include <signal.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sysexits.h>
#include <unistd.h>
#include <syslog.h>
#include <security/pam_appl.h>
#include <sys/stat.h>
#include <sys/types.h>
#include <sys/wait.h>

#ifdef HAVE_SELINUX
#include <selinux/selinux.h>
#include <selinux/restorecon.h>
#endif

extern char **environ;

// PAM 服务名
const char *SERVICE_NAME = "tigervnc";

// 主脚本进程号
static volatile pid_t script = -1;

// 守护进程完成通知管道
int daemon_pipe_fd = -1;

static int
begin_daemon(void)
{
    int devnull, fds[2];
    pid_t pid;

    /* 报告启动成功的管道 */
    if (pipe(fds) < 0) {
        perror("pipe");
        return -1;
    }

    /* 第一次 fork */
    pid = fork();
    if (pid < 0) {
        perror("fork");
        return -1;
    }

    if (pid != 0) {
        ssize_t len;
        char buf[1];

        close(fds[1]);

        /* 等子进程启动完 */
        len = read(fds[0], buf, 1);
        if (len != 1) {
            fprintf(stderr, "Failed to start session\n");
            _exit(EX_OSERR);
        }

        _exit(0);
    }

    close(fds[0]);
    daemon_pipe_fd = fds[1];

    /* 脱离终端 */
    if (setsid() < 0) {
        perror("setsid");
        return -1;
    }

    /* 还得再 fork 一次才能彻底脱离 */
    pid = fork();
    if (pid < 0) {
        perror("fork");
        return -1;
    }

    if (pid != 0)
        _exit(0);

    /* 一个安全的工作目录 */
    if (chdir("/") < 0) {
        perror("chdir");
        return -1;
    }

    /* 把标准输入输出全丢到 /dev/null */
    devnull = open("/dev/null", O_RDWR);
    if (devnull < 0) {
        fprintf(stderr, "Failed to open /dev/null: %s\n", strerror(errno));
        return -1;
    }
    if ((dup2(devnull, 0) < 0) ||
        (dup2(devnull, 1) < 0) ||
        (dup2(devnull, 2) < 0)) {
        perror("dup2");
        return -1;
    }
    if (devnull > 2)
        close(devnull);

    return 0;
}

static void
finish_daemon(void)
{
    if (write(daemon_pipe_fd, "+", 1) == -1) {}
    close(daemon_pipe_fd);
    daemon_pipe_fd = -1;
}

static void
sighandler(int sig)
{
    (void)sig;
    if (script > 0) {
        kill(script, SIGTERM);
    }
}

static void
setup_signals(void)
{
    struct sigaction act;

    memset(&act, 0, sizeof(act));
    act.sa_handler = sighandler;
    sigemptyset(&act.sa_mask);
    act.sa_flags = 0;

    sigaction(SIGHUP, &act, NULL);
    sigaction(SIGINT, &act, NULL);
    sigaction(SIGTERM, &act, NULL);
    sigaction(SIGQUIT, &act, NULL);
    sigaction(SIGPIPE, &act, NULL);
}

static int
conv(int num_msg,
     const struct pam_message **msg,
     struct pam_response **resp, void *appdata_ptr)
{
    (void)num_msg;
    (void)msg;
    (void)resp;
    (void)appdata_ptr;
    /* 开会话不该需要对话交互 */
    return PAM_CONV_ERR;
}

static pam_handle_t *
run_pam(int *pamret, const char *username, const char *display)
{
    pam_handle_t *pamh;

    /* 跟 PAM 打个招呼 */
    struct pam_conv pconv;
    pconv.conv = conv;
    pconv.appdata_ptr = NULL;
    *pamret = pam_start(SERVICE_NAME, username, &pconv, &pamh);
    if (*pamret != PAM_SUCCESS) {
        /* pam_strerror 要一个 pamh 参数，但 pam_start 失败的话
           pamh 就是无效的。实践中至少 Linux 上的 pam_strerror
           实现根本不用这个参数，但还是小心点——这儿就别调
           pam_strerror 了。 */
        syslog(LOG_CRIT, "pam_start failed: %d", *pamret);
        return NULL;
    }

    /* ConsoleKit 和 systemd（可能还有别的）用这个来判断
       会话是不是本地的。得设成一个不能被当成 localhost 的值。
       但我们不知道客户端地址，而且重连时还可能变。也不想设成
       某个文本串，因为那会触发 DNS 查询（比如 libaudit 干的）。
       干脆用文档保留段里的一个假 IPv4 地址。 */
    /* FIXME: 在纯 IPv6 的主机上这可能会报错 */
    *pamret = pam_set_item(pamh, PAM_RHOST, "203.0.113.20");
    if (*pamret != PAM_SUCCESS) {
        syslog(LOG_CRIT, "pam_set_item(PAM_RHOST) failed: %d (%s)",
               *pamret, pam_strerror(pamh, *pamret));
        return pamh;
    }

#ifdef PAM_XDISPLAY
    /* 让 PAM 模块用这个把会话标记成图形会话 */
    *pamret = pam_set_item(pamh, PAM_XDISPLAY, display);
    /* 注意：PAM_XDISPLAY 只有新版本的 PAM 才支持 */
    if (*pamret != PAM_BAD_ITEM && *pamret != PAM_SUCCESS) {
        syslog(LOG_CRIT, "pam_set_item(PAM_XDISPLAY) failed: %d (%s)",
               *pamret, pam_strerror(pamh, *pamret));
        return pamh;
    }
#endif

    /* 打开会话 */
    *pamret = pam_open_session(pamh, PAM_SILENT);
    if (*pamret != PAM_SUCCESS) {
        syslog(LOG_CRIT, "pam_open_session failed: %d (%s)",
               *pamret, pam_strerror(pamh, *pamret));
        return pamh;
    }

    return pamh;
}

static int
stop_pam(pam_handle_t * pamh, int pamret)
{
    /* 关闭会话 */
    if (pamret == PAM_SUCCESS) {
        pamret = pam_close_session(pamh, PAM_SILENT);
        if (pamret != PAM_SUCCESS) {
            syslog(LOG_ERR, "pam_close_session failed: %d (%s)",
                   pamret, pam_strerror(pamh, pamret));
        }
    }

    /* PAM 过了、而且我们跑在 SELinux 系统上，新的
       进程映像会在 root 上下文里执行。 */

    /* 说再见 */
    pamret = pam_end(pamh, pamret);
    if (pamret != PAM_SUCCESS) {
        /* 躲开 pam_strerror —— 我们手上没有 pamh。 */
        syslog(LOG_ERR, "pam_end failed: %d", pamret);
        return EX_OSERR;
    }
    return pamret;
}

static char *
getenvp(const char *name, char **envp)
{
    while (*envp) {
        size_t varlen;
        varlen = strcspn(*envp, "=");
        if (strncmp(*envp, name, varlen) == 0)
            return *envp + varlen + 1;
        envp++;
    }
    return NULL;
}

static char **
prepare_environ(pam_handle_t * pamh)
{
    char **pam_env, **child_env, **entry;
    int orig_count, pam_count;

    /* 这个函数把正常的环境变量和 PAM 的改动合并起来 */

    pam_env = pam_getenvlist(pamh);
    if (pam_env == NULL)
        return NULL;

    /*
     * 最坏情况是 PAM 只添加变量，所以就按这个假设分配内存。
     */
    orig_count = 0;
    for (entry = environ; *entry != NULL; entry++)
        orig_count++;
    pam_count = 0;
    for (entry = pam_env; *entry != NULL; entry++)
        pam_count++;

    child_env = calloc(orig_count + pam_count + 1, sizeof(char *));
    if (child_env == NULL)
        return NULL;

    memcpy(child_env, environ, sizeof(char *) * orig_count);
    for (entry = child_env; *entry != NULL; entry++) {
        *entry = strdup(*entry);
        if (*entry == NULL)     // FIXME: cleanup
            return NULL;
    }

    for (entry = pam_env; *entry != NULL; entry++) {
        size_t varlen;
        char **orig_entry;

        varlen = strcspn(*entry, "=") + 1;

        /* 检查是否要覆盖 */
        for (orig_entry = child_env; *orig_entry != NULL; orig_entry++) {
            if (strncmp(*entry, *orig_entry, varlen) != 0)
                continue;

            free(*orig_entry);
            *orig_entry = *entry;
            break;
        }

        /* 新变量？ */
        if (*orig_entry == NULL) {
            /*
             * orig_entry 会指向结尾那个空条目，所以直接接在这儿就行。
             * 新的 NULL 已经由 calloc() 准备好了。
             */
            *orig_entry = *entry;
        }
    }

    return child_env;
}

static void
switch_user(const char *username, uid_t uid, gid_t gid)
{
    // 得先改组相关的东西，因为只有 root 能干这个。
    if (setgid(gid) < 0) {
        syslog(LOG_CRIT, "setgid: %s", strerror(errno));
        _exit(EX_OSERR);
    }

    // 附加组。
    if (initgroups(username, gid) < 0) {
        syslog(LOG_CRIT, "initgroups: %s", strerror(errno));
        _exit(EX_OSERR);
    }

    // 设置 euid、ruid 和 suid
    if (setuid(uid) < 0) {
        syslog(LOG_CRIT, "setuid: %s", strerror(errno));
        _exit(EX_OSERR);
    }
}

static int
mkdir_p(const char *path_, mode_t mode)
{
  char *path = strdup(path_);
  char *p;

  for (p = path + 1; *p; p++) {
    if (*p == '/') {
      *p = '\0';
      if (mkdir(path, mode) == -1) {
        if (errno != EEXIST) {
          free(path);
          return -1;
        }
      }
      *p = '/';
    }
  }

  if (mkdir(path, mode) == -1) {
    free(path);
    return -1;
  }

  free(path);

  return 0;
}

static void
redir_stdio(const char *homedir, const char *display, char **envp)
{
    int fd;
    long hostlen;
    char* hostname = NULL, *xdgstate;
    char logdir[PATH_MAX], logfile[PATH_MAX], logfile_old[PATH_MAX], legacy[PATH_MAX];
    struct stat st;
    size_t fmt_len;

    fd = open("/dev/null", O_RDONLY);
    if (fd == -1) {
        syslog(LOG_CRIT, "Failure redirecting stdin: open: %s", strerror(errno));
        _exit(EX_OSERR);
    }
    if (dup2(fd, 0) == -1) {
        syslog(LOG_CRIT, "Failure redirecting stdin: dup2: %s", strerror(errno));
        _exit(EX_OSERR);
    }
    close(fd);

    xdgstate = getenvp("XDG_STATE_HOME", envp);
    if (xdgstate != NULL && xdgstate[0] == '/') {
        fmt_len = snprintf(logdir, sizeof(logdir), "%s/tigervnc", xdgstate);
        if (fmt_len >= sizeof(logdir)) {
            syslog(LOG_CRIT, "Log dir path too long");
            _exit(EX_OSERR);
        }
    } else {
        fmt_len = snprintf(logdir, sizeof(logdir), "%s/.local/state/tigervnc", homedir);
        if (fmt_len >= sizeof(logdir)) {
            syslog(LOG_CRIT, "Log dir path too long");
            _exit(EX_OSERR);
        }
    }

    snprintf(legacy, sizeof(legacy), "%s/.vnc", homedir);
    if (stat(logdir, &st) != 0 && stat(legacy, &st) == 0) {
        syslog(LOG_WARNING, "~/.vnc is deprecated, please consult 'man vncsession' for paths to migrate to.");
        strcpy(logdir, legacy);

#ifdef HAVE_SELINUX
        /* 这只是为了兼容老式目录的历史类型变化才需要的 */
        int result;
        if (selinux_file_context_verify(legacy, 0) == 0) {
            result = selinux_restorecon(legacy, SELINUX_RESTORECON_RECURSE);

            if (result < 0) {
                syslog(LOG_WARNING, "Failure restoring SELinux context for \"%s\": %s", legacy, strerror(errno));
            }
        }
#endif
    }

    if (mkdir_p(logdir, 0755) == -1) {
        if (errno != EEXIST) {
            syslog(LOG_CRIT, "Could not create VNC state directory \"%s\": %s", logdir, strerror(errno));
            _exit(EX_OSERR);
        }
    }

    hostlen = sysconf(_SC_HOST_NAME_MAX);
    if (hostlen < 0) {
      syslog(LOG_CRIT, "sysconf(_SC_HOST_NAME_MAX): %s", strerror(errno));
      _exit(EX_OSERR);
    }
    hostname = malloc(hostlen + 1);
    if (gethostname(hostname, hostlen + 1) == -1) {
        syslog(LOG_CRIT, "gethostname: %s", strerror(errno));
        free(hostname);
        _exit(EX_OSERR);
    }

    fmt_len = snprintf(logfile, sizeof(logfile), "/%s/%s%s.log", logdir, hostname, display);
    if (fmt_len >= sizeof(logfile)) {
        syslog(LOG_CRIT, "Log path too long");
        _exit(EX_OSERR);
    }
    fmt_len = snprintf(logfile_old, sizeof(logfile_old), "/%s/%s%s.log.old", logdir, hostname, display);
    if (fmt_len >= sizeof(logfile)) {
        syslog(LOG_CRIT, "Log.old path too long");
        _exit(EX_OSERR);
    }
    free(hostname);

    if (stat(logfile, &st) == 0) {
        if (rename(logfile, logfile_old) != 0) {
            syslog(LOG_CRIT, "Failure renaming log file \"%s\" to \"%s\": %s", logfile, logfile_old, strerror(errno));
            _exit(EX_OSERR);
        }
    }
    fd = open(logfile, O_CREAT | O_WRONLY | O_TRUNC, 0644);
    if (fd == -1) {
        syslog(LOG_CRIT, "Failure creating log file \"%s\": %s", logfile, strerror(errno));
        _exit(EX_OSERR);
    }
    if ((dup2(fd, 1) == -1) || (dup2(fd, 2) == -1)) {
        syslog(LOG_CRIT, "Failure redirecting stdout or stderr: %s", strerror(errno));
        _exit(EX_OSERR);
    }
    close(fd);
}

static void
close_fds(void)
{
    DIR *dir;
    struct dirent *entry;

    dir = opendir("/proc/self/fd");
    if (dir == NULL) {
        syslog(LOG_CRIT, "opendir: %s", strerror(errno));
        _exit(EX_OSERR);
    }

    // 日志用的文件描述符我们要关掉，所以干脆
    // 干净利落地做
    closelog();

    while ((entry = readdir(dir)) != NULL) {
        int fd;
        fd = atoi(entry->d_name);
        if (fd < 3)
            continue;
        close(fd);
    }

    closedir(dir);
}

static pid_t
run_script(const char *username, const char *display, char **envp)
{
    struct passwd *pwent;
    pid_t pid;
    const char *child_argv[3];

    pwent = getpwnam(username);
    if (pwent == NULL) {
        syslog(LOG_CRIT, "getpwnam: %s", strerror(errno));
        return -1;
    }

    pid = fork();
    if (pid < 0) {
        syslog(LOG_CRIT, "fork: %s", strerror(errno));
        return pid;
    }

    /* 现在有两个进程 */

    if (pid > 0)
        return pid;

    /* 子进程 */

    switch_user(pwent->pw_name, pwent->pw_uid, pwent->pw_gid);

    if (chdir(pwent->pw_dir) == -1) {
        syslog(LOG_CRIT, "chdir(\"%s\") failed: %s", pwent->pw_dir, strerror(errno));
        // 退回到 "/"
        if (chdir("/") == -1)
            syslog(LOG_CRIT, "chdir(\"%s\") failed: %s", "/", strerror(errno));
    }

    close_fds();

    redir_stdio(pwent->pw_dir, display, envp);

    // execvpe() 不是 POSIX 的，老版本 glibc 里没有
    // 先把所有东西清空
    while ((environ != NULL) && (*environ != NULL)) {
        char *var, *eq;
        var = strdup(*environ);
        eq = strchr(var, '=');
        if (eq)
            *eq = '\0';
        unsetenv(var);
        free(var);
    }

    // 再把想要的环境变量拷过去
    for (; *envp != NULL; envp++)
        putenv(*envp);

    // 给脚本搭一些基本的环境变量
    setenv("HOME", pwent->pw_dir, 1);
    setenv("SHELL", *pwent->pw_shell != '\0' ? pwent->pw_shell : "/bin/sh", 1);
    setenv("LOGNAME", pwent->pw_name, 1);
    setenv("USER", pwent->pw_name, 1);
    setenv("USERNAME", pwent->pw_name, 1);

    child_argv[0] = CMAKE_INSTALL_FULL_LIBEXECDIR "/vncserver";
    child_argv[1] = display;
    child_argv[2] = NULL;

    closelog();

    execvp(child_argv[0], (char*const*)child_argv);

    // execvp 失败
    openlog("vncsession", LOG_PID, LOG_AUTH);
    syslog(LOG_CRIT, "execvp: %s", strerror(errno));

    _exit(EX_OSERR);
}

static void
usage(void)
{
    fprintf(stderr, "Syntax:\n");
    fprintf(stderr, "    vncsession [-D] <username> <display>\n");
    exit(EX_USAGE);
}

int
main(int argc, char **argv)
{
    char pid_file[PATH_MAX];
    FILE *f;

    const char *username, *display;

    int opt, forking = 1;

    while ((opt = getopt(argc, argv, "D")) != -1) {
        switch (opt) {
        case 'D':
            forking = 0;
            break;
        default:
            usage();
        }
    }

    if ((argc != optind + 2) || (argv[optind +1][0] != ':'))
        usage();

    username = argv[argc - 2];
    display = argv[argc - 1];

    if (geteuid() != 0) {
        fprintf(stderr, "This program needs to be run as root!\n");
        return EX_USAGE;
    }

    if (getpwnam(username) == NULL) {
        if (errno == 0)
          fprintf(stderr, "User \"%s\" does not exist\n", username);
        else
          fprintf(stderr, "Cannot look up user \"%s\": %s\n",
                  username, strerror(errno));
        return EX_OSERR;
    }

    if (forking) {
        if (begin_daemon() == -1)
            return EX_OSERR;
    }

    openlog("vncsession", LOG_PID, LOG_AUTH);

    /* 表示这是个图形用户会话。得赶在 PAM 之前做，
       因为 pam_systemd.so 会看这些。 */
    if ((putenv("XDG_SESSION_CLASS=user") < 0) ||
        (putenv("XDG_SESSION_TYPE=x11") < 0)) {
        syslog(LOG_CRIT, "putenv: %s", strerror(errno));
        return EX_OSERR;
    }

    /* 初始化 PAM */
    int pamret;
    pam_handle_t *pamh = run_pam(&pamret, username, display);
    if (!pamh) {
        return EX_OSERR;
    }
    if (pamret != PAM_SUCCESS) {
        stop_pam(pamh, pamret);
        return EX_OSERR;
    }

    char **child_env;
    child_env = prepare_environ(pamh);
    if (child_env == NULL) {
        syslog(LOG_CRIT, "Failure creating child process environment");
        stop_pam(pamh, pamret);
        return EX_OSERR;
    }

    setup_signals();

    script = run_script(username, display, child_env);
    if (script == -1) {
        syslog(LOG_CRIT, "Failure starting vncserver script");
        stop_pam(pamh, pamret);
        return EX_OSERR;
    }

    snprintf(pid_file, sizeof(pid_file),
             "/run/vncsession-%s.pid", display);
    f = fopen(pid_file, "w");
    if (f == NULL) {
        syslog(LOG_ERR, "Failure creating pid file \"%s\": %s",
               pid_file, strerror(errno));
    } else {
        fprintf(f, "%ld\n", (long)getpid());
        fclose(f);
    }

    if (forking)
        finish_daemon();

    while (1) {
        int status;
        pid_t gotpid = waitpid(script, &status, 0);
        if (gotpid < 0) {
            if (errno != EINTR) {
                syslog(LOG_CRIT, "waitpid: %s", strerror(errno));
                exit(EXIT_FAILURE);
            }
            continue;
        }
        if (WIFEXITED(status)) {
            if (WEXITSTATUS(status) != 0) {
                syslog(LOG_WARNING,
                        "vncsession: vncserver exited with status=%d",
                        WEXITSTATUS(status));
            }
            break;
        }
        else if (WIFSIGNALED(status)) {
            syslog(LOG_WARNING,
                    "vncsession: vncserver was terminated by signal %d",
                    WTERMSIG(status));
            break;
        }
    }

    unlink(pid_file);

    stop_pam(pamh, pamret);

    return 0;
}
