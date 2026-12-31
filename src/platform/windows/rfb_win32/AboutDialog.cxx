/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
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
#include <build_time.h>   /* BUILD_TIMESTAMP：会变的值单独成头，避免带动全量重编 */
#endif

#include <core/LogWriter.h>

#include <rfb_win32/AboutDialog.h>
#include <rfb_win32/Win32Util.h>

using namespace rfb;
using namespace rfb::win32;

static core::LogWriter vlog("AboutDialog");

AboutDialog AboutDialog::instance;


AboutDialog::AboutDialog() : Dialog(GetModuleHandle(nullptr)) {
}

bool AboutDialog::showDialog() {
  return Dialog::showDialog(MAKEINTRESOURCE(DialogId));
}

void AboutDialog::initDialog() {
  // 设置编译时间字段
  SetWindowText(GetDlgItem(handle, BuildTime), BUILD_TIMESTAMP);

  // 取我们可执行文件的版本信息
  FileVersionInfo verInfo;

  SetWindowText(GetDlgItem(handle, Version), verInfo.getVerString("ProductVersion"));
  SetWindowText(GetDlgItem(handle, Copyright), verInfo.getVerString("LegalCopyright"));
  SetWindowText(GetDlgItem(handle, Description), verInfo.getVerString("ProductName"));
}
