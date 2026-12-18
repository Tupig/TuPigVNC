/* Copyright (C) 2002-2005 RealVNC Ltd.  All Rights Reserved.
 * Copyright 2011-2025 Pierre Ossman for Cendio AB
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

// -=- Configuration.h - 配置参数体系
//
// 这个头文件定义了一组类，用来表示不同类型的配置参数。每种参数
// 类型的实例都挂到某个 Configuration 实例上，各自有一个唯一的名字。
// Configuration 类提供一套通用 API：按名字找到参数、设置它的值，
// 这样就不用为每个平台写专门的代码。只要定义一个新参数并挂到
// Configuration 上，用户就能配置它了。
//
// 创建 Parameter 时如果没指定 Configuration，就默认用全局的那个。
//
// Configuration 可以「串」成组。每个组有一个根 Configuration，构造
// 组里其他成员时要把这个根的指针传进去。在根上调用 set() 和 get()
// 会遍历组里所有成员。
//
// 注意：支持多线程的平台上会加锁，保护复杂参数类型（比如字符串）
//     不被并发访问。
// 注意：把 Configuration 串成组、或者往 Configuration 里加 Parameter
//     时，不加锁。

#ifndef __CORE_CONFIGURATION_H__
#define __CORE_CONFIGURATION_H__

#include <limits.h>
#include <stdint.h>

#include <list>
#include <set>
#include <string>
#include <vector>

namespace core {

  class Parameter;

  // -=- Configuration（配置）
  //     用来访问参数的类。

  class Configuration {
  public:
    // - 新建一个 Configuration 对象
    Configuration() {}

    // - 把指定名字的参数设成给定值
    bool set(const char* param, const char* value, bool immutable=false);

    // - 取指定名字的参数
    Parameter* get(const char* param);

    // - 列出这个 Configuration 组里的所有参数
    void list(int width=79, int nameWidth=10);

    // - 从这个 Configuration 组里删掉一个参数
    bool remove(const char* param);

    // - handleArg
    // 把一个命令行参数解析进参数对象，返回用掉了
    // 几个参数
    int handleArg(int argc, char* argv[], int index);


    // - 遍历所有参数
    std::list<Parameter*>::iterator begin() { return params.begin(); }
    std::list<Parameter*>::iterator end() { return params.end(); }

    // - 返回参数个数
    //   参数数量是配置项个数，天然远小于 INT_MAX；显式转换避免
    //   size_t→int 的收窄告警（C4267）。
    int size() { return static_cast<int>(params.size()); }

    // - 取全局 Configuration 对象
    //   注意：这个调用不给 Configuration 系统加锁。
    //        只要有全局参数，就一定要把它们定义成全局对象，
    //        保证 global() 是在只有主线程在跑的时候被调用。
    static Configuration* global();

    // - 存放进程级全局参数的容器
    static bool setParam(const char* param, const char* value, bool immutable=false) {
      return global()->set(param, value, immutable);
    }
    static Parameter* getParam(const char* param) { return global()->get(param); }
    static void listParams(int width=79, int nameWidth=10) {
      global()->list(width, nameWidth);
    }
    static bool removeParam(const char* param) {
      return global()->remove(param);
    }
    static int handleParamArg(int argc, char* argv[], int index) {
      return global()->handleArg(argc, argv, index);
    }

  private:
    friend class Parameter;

    // - 参数列表
    std::list<Parameter*> params;

    // 进程级全局 Configuration 对象
    static Configuration* global_;
  };

  // -=- Parameter（参数）
  //     配置参数的基类。
  class Parameter {
  protected:
    Parameter(const char* name_, const char* desc_);

  public:
    virtual  ~Parameter();
    const char* getName() const;
    const char* getDescription() const;

    virtual bool setParam(const char* value)  = 0;
    virtual bool setParam();
    virtual std::string getDefaultStr() const = 0;
    virtual std::string getValueStr() const = 0;

    virtual bool isDefault() const;

    virtual void setImmutable();

  protected:
    friend class Configuration;

    Parameter* _next;
    bool immutable;
    std::string name;
    std::string description;
  };

  class AliasParameter : public Parameter {
  public:
    AliasParameter(const char* name_, Parameter* param_);
    bool setParam(const char* value) override;
    bool setParam() override;
    std::string getDefaultStr() const override;
    std::string getValueStr() const override;
    void setImmutable() override;
  private:
    Parameter* param;
  };

  class BoolParameter : public Parameter {
  public:
    BoolParameter(const char* name_, const char* desc_, bool v);
    bool setParam(const char* value) override;
    bool setParam() override;
    virtual void setParam(bool b);
    std::string getDefaultStr() const override;
    std::string getValueStr() const override;
    operator bool() const;
  protected:
    bool value;
    bool def_value;
  };

  class IntParameter : public Parameter {
  public:
    IntParameter(const char* name_, const char* desc_, int v,
                 int minValue=INT_MIN, int maxValue=INT_MAX);
    using Parameter::setParam;
    bool setParam(const char* value) override;
    virtual bool setParam(int v);
    std::string getDefaultStr() const override;
    std::string getValueStr() const override;
    operator int() const;
  protected:
    int value;
    int def_value;
    int minValue, maxValue;
  };

  class StringParameter : public Parameter {
  public:
    StringParameter(const char* name_, const char* desc_, const char* v);
    using Parameter::setParam;
    bool setParam(const char* value) override;
    std::string getDefaultStr() const override;
    std::string getValueStr() const override;
    operator const char*() const;
  protected:
    std::string value;
    std::string def_value;
  };

  class EnumParameter : public Parameter {
  public:
    EnumParameter(const char* name_, const char* desc_,
                  const std::set<const char*>& enums, const char* v);
    using Parameter::setParam;
    bool setParam(const char* value) override;
    std::string getDefaultStr() const override;
    std::string getValueStr() const override;
    bool operator==(const char* other) const;
    bool operator==(const std::string& other) const;
    bool operator!=(const char* other) const;
    bool operator!=(const std::string& other) const;

    // 故意不提供 operator const char*()，逼调用方用上面的
    // 比较运算符
  protected:
    std::string value;
    std::string def_value;
    std::set<std::string> enums;
  };

  class BinaryParameter : public Parameter {
  public:
    BinaryParameter(const char* name_, const char* desc_,
                    const uint8_t* v, size_t l);
    using Parameter::setParam;
    ~BinaryParameter() override;
    bool setParam(const char* value) override;
    virtual void setParam(const uint8_t* v, size_t l);
    std::string getDefaultStr() const override;
    std::string getValueStr() const override;

    std::vector<uint8_t> getData() const;

  protected:
    uint8_t* value;
    size_t length;
    uint8_t* def_value;
    size_t def_length;
  };

  template<typename ValueType>
  class ListParameter : public Parameter {
  public:
    typedef std::list<ValueType> ListType;
    typedef typename ListType::const_iterator const_iterator;

    ListParameter(const char* name_, const char* desc_,
                  const ListType& v);
    using Parameter::setParam;
    bool setParam(const char* value) override;
    virtual bool setParam(const ListType& v);
    std::string getDefaultStr() const override;
    std::string getValueStr() const override;

    const_iterator begin() const;
    const_iterator end() const;

  protected:
    virtual bool decodeEntry(const char* entry, ValueType* out) const = 0;
    virtual std::string encodeEntry(const ValueType& entry) const = 0;
    virtual bool validateEntry(const ValueType& entry) const;
    virtual ValueType normaliseEntry(const ValueType& entry) const;

  protected:
    ListType value;
    ListType def_value;
  };

  class IntListParameter : public ListParameter<int> {
  public:
    IntListParameter(const char* name_, const char* desc_,
                     const ListType& v,
                     int minValue=INT_MIN, int maxValue=INT_MAX);
  protected:
    bool decodeEntry(const char* entry, int* out) const override;
    std::string encodeEntry(const int& entry) const override;
    bool validateEntry(const int& entry) const override;

  protected:
    int minValue, maxValue;
  };

  class StringListParameter : public ListParameter<std::string> {
  public:
    StringListParameter(const char* name_, const char* desc_,
                        const std::list<const char*>& v);

    class const_iterator :  public ListType::const_iterator {
    public:
      const_iterator(const ListType::const_iterator& it) : ListType::const_iterator(it) {}
      const char* operator*() const { return (ListType::const_iterator::operator*()).c_str(); }
    };

    const_iterator begin() const;
    const_iterator end() const;

  protected:
    bool decodeEntry(const char* entry, std::string* out) const override;
    std::string encodeEntry(const std::string& entry) const override;
  };

  class EnumListEntry {
  public:
    EnumListEntry(const std::string& v);
    std::string getValueStr() const;
    bool operator==(const char* other) const;
    bool operator==(const std::string& other) const;
    bool operator!=(const char* other) const;
    bool operator!=(const std::string& other) const;
    // 故意不提供 operator const char*()，逼调用方用上面的
    // 比较运算符
  protected:
    std::string value;
  };

  class EnumListParameter : public ListParameter<std::string> {
  public:
    EnumListParameter(const char* name_, const char* desc_,
                      const std::set<const char*>& enums,
                      const std::list<const char*>& v);

    class const_iterator :  public ListType::const_iterator {
    public:
      const_iterator(const ListType::const_iterator& it) : ListType::const_iterator(it) {}
      const EnumListEntry operator*() const { return EnumListEntry(ListType::const_iterator::operator*()); }
      const EnumListEntry operator->() const { return EnumListEntry(*ListType::const_iterator::operator->()); }
    };

    const_iterator begin() const;
    const_iterator end() const;

  protected:
    bool decodeEntry(const char* entry, std::string* out) const override;
    std::string encodeEntry(const std::string& entry) const override;
    bool validateEntry(const std::string& entry) const override;
    std::string normaliseEntry(const std::string& entry) const override;

  protected:
    std::set<std::string> enums;
  };

};

#endif // __CORE_CONFIGURATION_H__
