/*
 * Copyright (C) 2004 Red Hat Inc.
 * Copyright (C) 2005 Martin Koegler
 * Copyright (C) 2010 TuPigVNC Team
 * Copyright (C) 2010 m-privacy GmbH
 * Copyright 2012-2025 Pierre Ossman for Cendio AB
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

#ifdef HAVE_CONFIG_H
#include <config.h>
#endif

#ifndef HAVE_GNUTLS
#error "This header should not be compiled without HAVE_GNUTLS defined"
#endif

#include <stdlib.h>
#ifndef WIN32
#include <unistd.h>
#endif

#include <core/certpaths.h>
#include <core/LogWriter.h>
#include <core/i18n.h>
#include <core/string.h>
#include <core/xdgdirs.h>

#include <rfb/CSecurityTLS.h>
#include <rfb/CConnection.h>
#include <rfb/Exception.h>

#include <rdr/TLSException.h>
#include <rdr/TLSSocket.h>

#include <gnutls/x509.h>

using namespace rfb;

static const char* configdirfn(const char* fn);

core::StringParameter CSecurityTLS::X509CA(
  "X509CA",
  _("受信任证书颁发机构的 X.509 证书路径"),
  configdirfn("x509_ca.pem"));
core::StringParameter CSecurityTLS::X509CRL(
  "X509CRL",
  _("X.509 证书吊销列表路径"),
  configdirfn("x509_crl.pem"));

static core::LogWriter vlog("TLS");

/*
 * 证书文件的默认路径（验收表 C6 / C8）。
 *
 * 搜索逻辑全在 core::selectCertPath 里——那个文件不依赖 GnuTLS，
 * 原生单元测试能真正跑到它（本文件在 Windows 构建里只在 GNUTLS_FOUND
 * 时才编译，改在这里的逻辑既编不到也验不了）。
 *
 * 两个位置的来源（Windows）：
 *   · 新位置：{app}\User，{app} 由 exe 目录推出（AppPaths.ResolveRoot 同款）。
 *   · 旧位置：**直接复用 getvncconfigdir()**。它就是旧版程序读写证书的
 *     目录——exe 同级 + User，安装目录不可写时回退 %LOCALAPPDATA%\TuPigVNC。
 *     复用它而不是自己算 {app}\bin\User，一是旧位置定义才不会错（绿色版
 *     exe 在根时新旧同为 {app}\User），二是试写探测和 LocalAppData 回退
 *     原样保留（R4）。
 *
 * 非 Windows：保持原样 getvncconfigdir() + "/" + fn，不参与新旧位置搜索
 * （那边没有「安装布局」这回事，改了就是回归）。
 *
 * ⚠️ 返回值语义保持原样：指向**调用方自己的静态缓冲**。
 * X509CA / X509CRL 是全局对象，构造时各求值一次，Configuration 会把
 * 结果拷成 std::string。因此两个文件各自独立求值、互不覆盖——
 * 不要改成共用一块静态缓冲，否则 CA 和 CRL 会拿到同一个路径。
 */
static const char* configdirfn(const char* fn)
{
  static char full_path[PATH_MAX];

#ifdef _WIN32
  const char* exeDir = core::getvncinstallroot();
  if (exeDir == nullptr)
    return "";

  const std::string newDir = core::newCertDir(exeDir);

  /* 旧位置：旧版实际目录（含可写回退）。拿不到就当没有旧位置。 */
  const char* legacyDir = core::getvncconfigdir();
  const std::string oldDir = (legacyDir != nullptr) ? legacyDir : std::string();

  const std::string selected = core::selectCertPath(newDir, oldDir, fn);
  if (selected.size() >= sizeof(full_path))
    return "";
  snprintf(full_path, sizeof(full_path), "%s", selected.c_str());
  return full_path;
#else
  const char* configdir = core::getvncconfigdir();
  if (configdir == nullptr)
    return "";
  snprintf(full_path, sizeof(full_path), "%s/%s", configdir, fn);
  return full_path;
#endif
}

CSecurityTLS::CSecurityTLS(CConnection* cc_, bool _anon)
  : CSecurity(cc_), session(nullptr),
    anon_cred(nullptr), cert_cred(nullptr),
    anon(_anon), tlssock(nullptr),
    rawis(nullptr), rawos(nullptr)
{
  int err = gnutls_global_init();
  if (err != GNUTLS_E_SUCCESS)
    throw rdr::tls_error(_("初始化 GnuTLS 失败"), err);
}

void CSecurityTLS::shutdown()
{
  if (tlssock)
    tlssock->shutdown();

  if (anon_cred) {
    gnutls_anon_free_client_credentials(anon_cred);
    anon_cred = nullptr;
  }

  if (cert_cred) {
    gnutls_certificate_free_credentials(cert_cred);
    cert_cred = nullptr;
  }

  if (rawis && rawos) {
    cc->setStreams(rawis, rawos);
    rawis = nullptr;
    rawos = nullptr;
  }

  if (tlssock) {
    delete tlssock;
    tlssock = nullptr;
  }

  if (session) {
    gnutls_deinit(session);
    session = nullptr;
  }
}


CSecurityTLS::~CSecurityTLS()
{
  shutdown();

  gnutls_global_deinit();
}

bool CSecurityTLS::processMsg()
{
  rdr::InStream* is = cc->getInStream();
  rdr::OutStream* os = cc->getOutStream();
  client = cc;

  if (!session) {
    int ret;

    if (!is->hasData(1))
      return false;

    if (is->readU8() == 0)
      throw protocol_error(
        _("服务器初始化 TLS 会话失败"));

    ret = gnutls_init(&session, GNUTLS_CLIENT);
    if (ret != GNUTLS_E_SUCCESS)
      throw rdr::tls_error(_("初始化 GnuTLS 会话失败"),
                           ret);

    ret = gnutls_set_default_priority(session);
    if (ret != GNUTLS_E_SUCCESS)
      throw rdr::tls_error(_("配置 GnuTLS 优先级失败"),
                           ret);

    setParam();

    tlssock = new rdr::TLSSocket(is, os, session);

    rawis = is;
    rawos = os;
  }

  try {
    if (!tlssock->handshake())
      return false;
  } catch (std::exception&) {
    shutdown();
    throw;
  }

  vlog.debug("TLS handshake completed with %s",
             gnutls_session_get_desc(session));

  checkSession();

  cc->setStreams(&tlssock->inStream(), &tlssock->outStream());

  return true;
}

void CSecurityTLS::setParam()
{
  static const char kx_anon_priority[] = "+ANON-ECDH:+ANON-DH";

  int ret;

  // 指定了自定义的优先级字符串？
  if (strcmp(Security::GnuTLSPriority, "") != 0) {
    std::string prio;
    const char *err;

    prio = (const char*)Security::GnuTLSPriority;
    if (anon) {
      prio += ":";
      prio += kx_anon_priority;
    }

    ret = gnutls_priority_set_direct(session, prio.c_str(), &err);
    if (ret != GNUTLS_E_SUCCESS) {
      if (ret == GNUTLS_E_INVALID_REQUEST)
        vlog.error(_("GnuTLS 优先级字符串语法错误：%s"),
                   err);
      throw rdr::tls_error(_("配置 GnuTLS 优先级失败"),
                           ret);
    }
  } else if (anon) {
    const char *err;

#if GNUTLS_VERSION_NUMBER >= 0x030603
    ret = gnutls_set_default_priority_append(session, kx_anon_priority, &err, 0);
    if (ret != GNUTLS_E_SUCCESS) {
      if (ret == GNUTLS_E_INVALID_REQUEST)
        vlog.error(_("GnuTLS 优先级字符串语法错误：%s"),
                   err);
      throw rdr::tls_error(_("配置 GnuTLS 优先级失败"),
                           ret);
    }
#else
    std::string prio;

  // 不知道系统的默认优先级是什么，就猜成上游 GnuTLS 的
    prio = "NORMAL";
    prio += ":";
    prio += kx_anon_priority;

    ret = gnutls_priority_set_direct(session, prio.c_str(), &err);
    if (ret != GNUTLS_E_SUCCESS) {
      if (ret == GNUTLS_E_INVALID_REQUEST)
        vlog.error(_("GnuTLS 优先级字符串语法错误：%s"),
                   err);
      throw rdr::tls_error(_("配置 GnuTLS 优先级失败"),
                           ret);
    }
#endif
  }

  if (anon) {
    ret = gnutls_anon_allocate_client_credentials(&anon_cred);
    if (ret != GNUTLS_E_SUCCESS)
      throw rdr::tls_error("gnutls_anon_allocate_client_credentials()", ret);

    ret = gnutls_credentials_set(session, GNUTLS_CRD_ANON, anon_cred);
    if (ret != GNUTLS_E_SUCCESS)
      throw rdr::tls_error("gnutls_credentials_set()", ret);

    vlog.debug("Anonymous session has been set");
  } else {
    const char* hostname;
    size_t len;
    bool valid;

    ret = gnutls_certificate_allocate_credentials(&cert_cred);
    if (ret != GNUTLS_E_SUCCESS)
      throw rdr::tls_error("gnutls_certificate_allocate_credentials()", ret);

    if (gnutls_certificate_set_x509_system_trust(cert_cred) < 1)
      vlog.error(_("加载系统证书信任存储失败"));

    if (gnutls_certificate_set_x509_trust_file(cert_cred, X509CA, GNUTLS_X509_FMT_PEM) < 0)
      vlog.error(_("加载用户指定的证书颁发机构失败"));

    if (gnutls_certificate_set_x509_crl_file(cert_cred, X509CRL, GNUTLS_X509_FMT_PEM) < 0)
      vlog.error(_("加载用户指定的证书吊销列表失败"));

    ret = gnutls_credentials_set(session, GNUTLS_CRD_CERTIFICATE, cert_cred);
    if (ret != GNUTLS_E_SUCCESS)
      throw rdr::tls_error("gnutls_credentials_set()", ret);

  // 只允许 DNS 主机名，给别的东西（比如 IPv6 地址）
  // 有些服务端会直接拒绝连接
    hostname = client->getServerName();
    len = strlen(hostname);
    valid = true;
    for (size_t i = 0; i < len; i++) {
      if (!isalnum(hostname[i]) && hostname[i] != '.')
        valid = false;
    }

    if (valid) {
      if (gnutls_server_name_set(session, GNUTLS_NAME_DNS,
                                 client->getServerName(),
                                 strlen(client->getServerName())) != GNUTLS_E_SUCCESS)
        vlog.error(_("为 TLS 握手配置服务器名称失败"));
    }

    vlog.debug("X509 session has been set");
  }
}

void CSecurityTLS::checkSession()
{
  unsigned int status;

  const gnutls_datum_t *cert_list;
  unsigned int cert_list_size = 0;
  int err;

  if (anon)
    return;

  if (gnutls_certificate_type_get(session) != GNUTLS_CRT_X509) {
    gnutls_alert_send(session, GNUTLS_AL_FATAL,
                      GNUTLS_A_UNSUPPORTED_CERTIFICATE);
    throw protocol_error(_("Unsupported certificate type"));
  }

  err = gnutls_certificate_verify_peers3(session,
                                         client->getServerName(),
                                         &status);
  if (err != 0) {
    vlog.error(_("服务器证书验证失败：%s"),
               gnutls_strerror(err));
    gnutls_alert_send_appropriate(session, err);
    throw rdr::tls_error(_("服务器证书验证失败"),
                         err);
  }

  // 全绿了？
  if (status == 0)
    return;

  cert_list = gnutls_certificate_get_peers(session, &cert_list_size);
  if (!cert_list_size) {
    gnutls_alert_send(session, GNUTLS_AL_FATAL,
                      GNUTLS_A_UNSUPPORTED_CERTIFICATE);
    throw protocol_error(_("Empty certificate chain"));
  }

  try {
  // 只处理服务端自己的证书，不处理签发者的
    if (!cc->verifyCertificate(status, cert_list[0].data,
                              cert_list[0].size)) {
      gnutls_alert_send(session, GNUTLS_AL_FATAL,
                        GNUTLS_A_BAD_CERTIFICATE);
      throw auth_cancelled();
    }
  } catch(rdr::tls_error& e) {
    gnutls_alert_send_appropriate(session, e.err);
    throw;
  }
}
