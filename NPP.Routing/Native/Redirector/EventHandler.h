#pragma once
#ifndef EVENTHANDLER_H
#define EVENTHANDLER_H
#include "Based.h"
#include "SocksHelper.h"

bool eh_init();
void eh_begin_shutdown();
void eh_free();
bool eh_append_rules(const wchar_t* const* patterns, size_t count);
bool eh_remove_rules(const size_t* indexes, size_t count);
bool eh_set_path_rules(const wchar_t* const* paths, const wchar_t* const* owners, size_t count, bool live);
size_t eh_read_downloads(ULONG64* values, size_t capacity);

void threadStart();
void threadEnd();
void tcpConnectRequest(ENDPOINT_ID id, PNF_TCP_CONN_INFO info);
void tcpConnected(ENDPOINT_ID id, PNF_TCP_CONN_INFO info);
void tcpCanSend(ENDPOINT_ID id);
void tcpSend(ENDPOINT_ID id, const char* buffer, int length);
void tcpCanReceive(ENDPOINT_ID id);
void tcpReceive(ENDPOINT_ID id, const char* buffer, int length);
void tcpClosed(ENDPOINT_ID id, PNF_TCP_CONN_INFO info);
void udpCreated(ENDPOINT_ID id, PNF_UDP_CONN_INFO info);
void udpConnectRequest(ENDPOINT_ID id, PNF_UDP_CONN_REQUEST info);
void udpCanSend(ENDPOINT_ID id);
void udpSend(ENDPOINT_ID id, const unsigned char* target, const char* buffer, int length, PNF_UDP_OPTIONS options);
void udpCanReceive(ENDPOINT_ID id);
void udpReceive(ENDPOINT_ID id, const unsigned char* target, const char* buffer, int length, PNF_UDP_OPTIONS options);
void udpClosed(ENDPOINT_ID id, PNF_UDP_CONN_INFO info);

#endif
