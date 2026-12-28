// HTTP/2 server for the settings-raise rows (#704): it raises and lowers its own SETTINGS again and again while the
// client uploads. libnghttp2 enforces the old values until the client's SETTINGS ACK arrives (RFC 9113 Section 6.5.3:
// nghttp2_session_on_settings_received -> nghttp2_session_update_local_settings) and answers a frame that uses a raised
// value too early with FRAME_SIZE_ERROR, FLOW_CONTROL_ERROR or COMPRESSION_ERROR. This file only decides when to send
// SETTINGS and WINDOW_UPDATE and counts frames; it has no protocol check of its own.
//
//   POST /raise/<setting>  max-frame-size | initial-window-size | header-table-size | all: starts the raise/lower
//                          cycle of this connection; answers "received <bytes>\n" after the whole body
//   GET /stats             the connection's counters, "name=value" separated by spaces
//   GET anything else      "ok\n"
//
// One thread per connection, TLS with ALPN h2 on 8443, certificate and key from /pki (Tools~/h2-interop/run.sh).
#include <arpa/inet.h>
#include <netinet/tcp.h>
#include <nghttp2/nghttp2.h>
#include <openssl/err.h>
#include <openssl/ssl.h>
#include <pthread.h>
#include <signal.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>

// The low window is one full DATA frame and a rest, so a client that takes the raised window before its ACK overruns
// the low one with its next frame. The client's encoder never uses more than the default table size of 4096, so only a
// raise from below it changes what the client sends.
enum { LOW_FRAME = 16384, HIGH_FRAME = 32768 };
enum { LOW_WINDOW = 20000, HIGH_WINDOW = 256 * 1024 };
enum { LOW_TABLE = 0, HIGH_TABLE = 4096 };
enum { CONNECTION_WINDOW = 64 * 1024 * 1024 };
enum { RAISE_FRAME = 1, RAISE_WINDOW = 2, RAISE_TABLE = 4 };
typedef struct stream {
  struct stream *next; // connection.streams
  int32_t id;
  char path[64];
  int is_upload;
  size_t received;
  size_t withheld; // received DATA not yet returned to the client as window
  char body[256];
  size_t body_length, body_sent;
} stream;

typedef struct {
  SSL *ssl;
  stream *streams;
  int raise;            // RAISE_* bits, 0 until a /raise/ request
  int high;             // the last SETTINGS submitted carried the high values
  int settings_pending; // a SETTINGS frame was submitted and its ACK has not arrived
  int raise_in_flight;  // a raise was sent and its ACK has not arrived
  int lowering;         // a SETTINGS frame with the low values was submitted and its ACK has not arrived
  int high_in_force;    // the client acknowledged the high values and nothing was submitted since
  int used;             // RAISE_* bits of the values the client used since high_in_force was set
  int data_since_ack;
  int32_t open_uploads;
  // Counters (/stats).
  unsigned raises, raises_used, data_before_ack, headers_before_ack;
} connection;

// libnghttp2 checks a stream's DATA against the window minus what was received and not returned. Returning it at once,
// as its automatic WINDOW_UPDATE does, would hide a client that takes a raised window too early, so nothing is returned
// from the ACK of a low window until the ACK of the next raise.
static void return_window(nghttp2_session *session, connection *c, stream *s) {
  if (s->withheld == 0 || ((c->raise & RAISE_WINDOW) && !c->high_in_force && !c->lowering))
    return;
  if (nghttp2_session_consume_stream(session, s->id, s->withheld) != 0)
    abort();
  s->withheld = 0;
}

// A raise follows the first DATA frame after the ACK of the low values, so the client is uploading when it arrives
// (more frames might never come: the low window lets only one or two through). The high values stay until the client has
// used every one of them.
static void step_settings(nghttp2_session *session, connection *c) {
  if (!c->raise || c->settings_pending || c->open_uploads == 0)
    return;
  if (c->high ? c->used != c->raise : c->data_since_ack == 0)
    return;
  int high = !c->high;
  nghttp2_settings_entry entries[3];
  size_t n = 0;
  if (c->raise & RAISE_FRAME)
    entries[n++] = (nghttp2_settings_entry){NGHTTP2_SETTINGS_MAX_FRAME_SIZE, high ? HIGH_FRAME : LOW_FRAME};
  if (c->raise & RAISE_WINDOW)
    entries[n++] = (nghttp2_settings_entry){NGHTTP2_SETTINGS_INITIAL_WINDOW_SIZE, high ? HIGH_WINDOW : LOW_WINDOW};
  if (c->raise & RAISE_TABLE)
    entries[n++] = (nghttp2_settings_entry){NGHTTP2_SETTINGS_HEADER_TABLE_SIZE, high ? HIGH_TABLE : LOW_TABLE};
  if (nghttp2_submit_settings(session, NGHTTP2_FLAG_NONE, entries, n) != 0)
    abort();
  c->high = high;
  c->settings_pending = 1;
  c->lowering = !high;
  c->high_in_force = 0;
}

// The client used the raised value of one setting after its ACK.
static void mark_used(connection *c, int setting) {
  if (!c->high_in_force || !(c->raise & setting) || (c->used & setting))
    return;
  c->used |= setting;
  if (c->used == c->raise)
    c->raises_used++;
}

static ssize_t read_body(nghttp2_session *session, int32_t id, uint8_t *buf, size_t length, uint32_t *flags,
                         nghttp2_data_source *source, void *user) {
  (void)session, (void)id, (void)user;
  stream *s = source->ptr;
  size_t n = s->body_length - s->body_sent;
  if (n > length)
    n = length;
  memcpy(buf, s->body + s->body_sent, n);
  s->body_sent += n;
  if (s->body_sent == s->body_length)
    *flags |= NGHTTP2_DATA_FLAG_EOF;
  return (ssize_t)n;
}

static void respond(nghttp2_session *session, connection *c, int32_t id, stream *s) {
  if (s->is_upload)
    snprintf(s->body, sizeof s->body, "received %zu\n", s->received);
  else if (strcmp(s->path, "/stats") == 0)
    snprintf(s->body, sizeof s->body,
             "raises=%u raises_used=%u data_before_ack=%u headers_before_ack=%u", c->raises, c->raises_used,
             c->data_before_ack, c->headers_before_ack);
  else
    snprintf(s->body, sizeof s->body, "ok\n");
  s->body_length = strlen(s->body);

  nghttp2_nv status = {(uint8_t *)":status", (uint8_t *)"200", 7, 3, NGHTTP2_NV_FLAG_NONE};
  nghttp2_data_provider provider = {.source = {.ptr = s}, .read_callback = read_body};
  if (nghttp2_submit_response(session, id, &status, 1, &provider) != 0)
    abort();
}

static int on_begin_headers(nghttp2_session *session, const nghttp2_frame *frame, void *user) {
  connection *c = user;
  if (frame->hd.type == NGHTTP2_HEADERS && frame->headers.cat == NGHTTP2_HCAT_REQUEST) {
    stream *s = calloc(1, sizeof *s);
    if (!s)
      abort();
    s->id = frame->hd.stream_id;
    s->next = c->streams;
    c->streams = s;
    nghttp2_session_set_stream_user_data(session, s->id, s);
  }
  return 0;
}

static int on_header(nghttp2_session *session, const nghttp2_frame *frame, const uint8_t *name, size_t name_length,
                     const uint8_t *value, size_t value_length, uint8_t flags, void *user) {
  (void)flags, (void)user;
  stream *s = nghttp2_session_get_stream_user_data(session, frame->hd.stream_id);
  if (s && name_length == 5 && memcmp(name, ":path", 5) == 0)
    snprintf(s->path, sizeof s->path, "%.*s", (int)value_length, (const char *)value);
  return 0;
}

static int on_frame_recv(nghttp2_session *session, const nghttp2_frame *frame, void *user) {
  connection *c = user;
  int32_t id = frame->hd.stream_id;
  stream *s = id ? nghttp2_session_get_stream_user_data(session, id) : NULL;

  if (frame->hd.type == NGHTTP2_SETTINGS && (frame->hd.flags & NGHTTP2_FLAG_ACK)) {
    // libnghttp2 has applied the acknowledged values by now.
    c->raise_in_flight = 0;
    c->settings_pending = 0;
    c->high_in_force = c->high;
    c->data_since_ack = 0;
    c->used = 0;
    c->lowering = 0;
    for (stream *open = c->streams; open; open = open->next)
      return_window(session, c, open);
  } else if (frame->hd.type == NGHTTP2_HEADERS) {
    if (c->raise_in_flight)
      c->headers_before_ack++;
    if (nghttp2_session_get_hd_inflate_dynamic_table_size(session) > LOW_TABLE)
      mark_used(c, RAISE_TABLE);
    if (s && strncmp(s->path, "/raise/", 7) == 0) {
      const char *setting = s->path + 7;
      s->is_upload = 1;
      c->open_uploads++;
      c->raise = strcmp(setting, "max-frame-size") == 0        ? RAISE_FRAME
                 : strcmp(setting, "initial-window-size") == 0 ? RAISE_WINDOW
                 : strcmp(setting, "header-table-size") == 0   ? RAISE_TABLE
                                                               : RAISE_FRAME | RAISE_WINDOW | RAISE_TABLE;
    }
  } else if (frame->hd.type == NGHTTP2_DATA) {
    if (c->raise_in_flight)
      c->data_before_ack++;
    if (frame->hd.length > LOW_FRAME)
      mark_used(c, RAISE_FRAME);
    c->data_since_ack++;
  }

  if (s && (frame->hd.type == NGHTTP2_HEADERS || frame->hd.type == NGHTTP2_DATA) &&
      (frame->hd.flags & NGHTTP2_FLAG_END_STREAM)) {
    respond(session, c, id, s);
  }
  step_settings(session, c);
  return 0;
}

static int on_data(nghttp2_session *session, uint8_t flags, int32_t id, const uint8_t *data, size_t length,
                   void *user) {
  (void)flags, (void)data;
  connection *c = user;
  stream *s = nghttp2_session_get_stream_user_data(session, id);
  if (nghttp2_session_consume_connection(session, length) != 0)
    abort();
  if (s) {
    s->received += length;
    s->withheld += length;
    return_window(session, c, s);
  }
  // More than the low window received since the last WINDOW_UPDATE: the client uses the raised one.
  if (nghttp2_session_get_stream_effective_recv_data_length(session, id) > LOW_WINDOW)
    mark_used(c, RAISE_WINDOW);
  return 0;
}

static int on_frame_send(nghttp2_session *session, const nghttp2_frame *frame, void *user) {
  (void)session;
  connection *c = user;
  if (frame->hd.type == NGHTTP2_SETTINGS && !(frame->hd.flags & NGHTTP2_FLAG_ACK) && c->high) {
    c->raises++;
    c->raise_in_flight = 1;
  } else if (frame->hd.type == NGHTTP2_GOAWAY) {
    printf("GOAWAY %s: %.*s (raises=%u, a raise waits for its ACK: %s)\n",
           nghttp2_http2_strerror(frame->goaway.error_code), (int)frame->goaway.opaque_data_len,
           (const char *)frame->goaway.opaque_data, c->raises, c->raise_in_flight ? "yes" : "no");
  } else if (frame->hd.type == NGHTTP2_RST_STREAM) {
    printf("RST_STREAM %s on stream %d (raises=%u, a raise waits for its ACK: %s)\n",
           nghttp2_http2_strerror(frame->rst_stream.error_code), frame->hd.stream_id, c->raises,
           c->raise_in_flight ? "yes" : "no");
  }
  return 0;
}

static int on_stream_close(nghttp2_session *session, int32_t id, uint32_t error, void *user) {
  (void)error;
  connection *c = user;
  stream *s = nghttp2_session_get_stream_user_data(session, id);
  if (!s)
    return 0;
  if (s->is_upload)
    c->open_uploads--;
  stream **link = &c->streams;
  while (*link != s)
    link = &(*link)->next;
  *link = s->next;
  free(s);
  return 0;
}

static int flush(connection *c, nghttp2_session *session) {
  const uint8_t *data;
  ssize_t n;
  while ((n = nghttp2_session_mem_send(session, &data)) > 0) {
    if (SSL_write(c->ssl, data, (int)n) <= 0)
      return -1;
  }
  return n == 0 ? 0 : -1;
}

static void serve(connection *c) {
  nghttp2_session_callbacks *callbacks;
  nghttp2_session *session;
  if (nghttp2_session_callbacks_new(&callbacks) != 0)
    abort();
  nghttp2_session_callbacks_set_on_begin_headers_callback(callbacks, on_begin_headers);
  nghttp2_session_callbacks_set_on_header_callback(callbacks, on_header);
  nghttp2_session_callbacks_set_on_frame_recv_callback(callbacks, on_frame_recv);
  nghttp2_session_callbacks_set_on_data_chunk_recv_callback(callbacks, on_data);
  nghttp2_session_callbacks_set_on_frame_send_callback(callbacks, on_frame_send);
  nghttp2_session_callbacks_set_on_stream_close_callback(callbacks, on_stream_close);
  nghttp2_option *option;
  if (nghttp2_option_new(&option) != 0)
    abort();
  nghttp2_option_set_no_auto_window_update(option, 1);
  if (nghttp2_session_server_new2(&session, callbacks, c, option) != 0)
    abort();
  nghttp2_option_del(option);
  nghttp2_session_callbacks_del(callbacks);

  nghttp2_settings_entry initial[] = {
      {NGHTTP2_SETTINGS_MAX_CONCURRENT_STREAMS, 100},
      {NGHTTP2_SETTINGS_HEADER_TABLE_SIZE, LOW_TABLE},
  };
  if (nghttp2_submit_settings(session, NGHTTP2_FLAG_NONE, initial, 2) != 0 ||
      nghttp2_session_set_local_window_size(session, NGHTTP2_FLAG_NONE, 0, CONNECTION_WINDOW) != 0)
    abort();
  c->settings_pending = 1;

  uint8_t buf[16384];
  while (flush(c, session) == 0 && (nghttp2_session_want_read(session) || nghttp2_session_want_write(session))) {
    int n = SSL_read(c->ssl, buf, sizeof buf);
    if (n <= 0)
      break;
    ssize_t rv = nghttp2_session_mem_recv(session, buf, (size_t)n);
    if (rv < 0) {
      printf("nghttp2_session_mem_recv: %s\n", nghttp2_strerror((int)rv));
      flush(c, session);
      break;
    }
  }
  nghttp2_session_del(session);
  while (c->streams) {
    stream *s = c->streams;
    c->streams = s->next;
    free(s);
  }
}

static int select_h2(SSL *ssl, const unsigned char **out, unsigned char *out_length, const unsigned char *in,
                     unsigned int in_length, void *arg) {
  (void)ssl, (void)arg;
  return SSL_select_next_proto((unsigned char **)out, out_length, (const unsigned char *)"\x02h2", 3, in, in_length) ==
                 OPENSSL_NPN_NEGOTIATED
             ? SSL_TLSEXT_ERR_OK
             : SSL_TLSEXT_ERR_ALERT_FATAL;
}

static void *connection_thread(void *arg) {
  connection *c = arg;
  int fd = SSL_get_fd(c->ssl);
  if (SSL_accept(c->ssl) == 1) {
    serve(c);
    // Read what the client still sends before closing: a close with unread bytes resets the connection and can
    // take the GOAWAY away from the client.
    SSL_shutdown(c->ssl);
    shutdown(fd, SHUT_WR);
    struct timeval timeout = {.tv_sec = 5};
    setsockopt(fd, SOL_SOCKET, SO_RCVTIMEO, &timeout, sizeof timeout);
    char sink[16384];
    while (recv(fd, sink, sizeof sink, 0) > 0) {
    }
  }
  ERR_clear_error();
  SSL_free(c->ssl);
  close(fd);
  free(c);
  return NULL;
}

int main(void) {
  signal(SIGPIPE, SIG_IGN);
  setvbuf(stdout, NULL, _IOLBF, 0);
  SSL_CTX *ctx = SSL_CTX_new(TLS_server_method());
  if (!ctx || SSL_CTX_use_certificate_chain_file(ctx, "/pki/leaf-valid.pem") != 1 ||
      SSL_CTX_use_PrivateKey_file(ctx, "/pki/leaf.key", SSL_FILETYPE_PEM) != 1) {
    ERR_print_errors_fp(stderr);
    return 1;
  }
  SSL_CTX_set_min_proto_version(ctx, TLS1_2_VERSION);
  SSL_CTX_set_alpn_select_cb(ctx, select_h2, NULL);

  int listener = socket(AF_INET, SOCK_STREAM, 0);
  int one = 1;
  setsockopt(listener, SOL_SOCKET, SO_REUSEADDR, &one, sizeof one);
  struct sockaddr_in address = {.sin_family = AF_INET, .sin_port = htons(8443), .sin_addr.s_addr = htonl(INADDR_ANY)};
  if (listener < 0 || bind(listener, (struct sockaddr *)&address, sizeof address) != 0 || listen(listener, 64) != 0) {
    perror("listen on 8443");
    return 1;
  }
  printf("libnghttp2 %s, listening on 8443\n", nghttp2_version(0)->version_str);

  for (;;) {
    int fd = accept(listener, NULL, NULL);
    if (fd < 0)
      continue;
    setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &one, sizeof one);
    connection *c = calloc(1, sizeof *c);
    if (!c || !(c->ssl = SSL_new(ctx)) || SSL_set_fd(c->ssl, fd) != 1)
      abort();
    pthread_t thread;
    if (pthread_create(&thread, NULL, connection_thread, c) != 0)
      abort();
    pthread_detach(thread);
  }
}
