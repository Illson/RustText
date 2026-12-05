#include <stdint.h>
#include <stdlib.h>
#include <string.h>
#include "tree_sitter/api.h"

/* Laboratory-only allocator accounting. The parser is used serially. */
typedef struct { size_t size; } Header;
static uint64_t live_bytes, peak_bytes, allocations;
static void *tracked_malloc(size_t size) {
  if (size > SIZE_MAX - sizeof(Header)) return NULL;
  Header *p = malloc(sizeof(Header) + size);
  if (!p) return NULL;
  p->size = size; live_bytes += size; allocations++;
  if (live_bytes > peak_bytes) peak_bytes = live_bytes;
  return p + 1;
}
static void tracked_free(void *ptr) {
  if (!ptr) return;
  Header *p = (Header *)ptr - 1;
  live_bytes -= p->size; free(p);
}
static void *tracked_calloc(size_t count, size_t size) {
  if (size && count > SIZE_MAX / size) return NULL;
  void *p = tracked_malloc(count * size);
  if (p) memset(p, 0, count * size);
  return p;
}
static void *tracked_realloc(void *ptr, size_t size) {
  if (!ptr) return tracked_malloc(size);
  if (!size) { tracked_free(ptr); return NULL; }
  if (size > SIZE_MAX - sizeof(Header)) return NULL;
  Header *old = (Header *)ptr - 1;
  size_t old_size = old->size;
  Header *p = realloc(old, sizeof(Header) + size);
  if (!p) return NULL;
  p->size = size; live_bytes = live_bytes - old_size + size; allocations++;
  if (live_bytes > peak_bytes) peak_bytes = live_bytes;
  return p + 1;
}
void lab_allocator_init(void) { ts_set_allocator(tracked_malloc, tracked_calloc, tracked_realloc, tracked_free); }
uint64_t lab_live_bytes(void) { return live_bytes; }
uint64_t lab_peak_bytes(void) { return peak_bytes; }
uint64_t lab_allocations(void) { return allocations; }
void lab_peak_reset(void) { peak_bytes = live_bytes; allocations = 0; }
void lab_release(void *ptr) { tracked_free(ptr); }
static uint64_t digest_node(TSNode node, uint64_t hash) {
  hash = (hash ^ ts_node_symbol(node)) * UINT64_C(1099511628211);
  hash = (hash ^ ts_node_start_byte(node)) * UINT64_C(1099511628211);
  hash = (hash ^ ts_node_end_byte(node)) * UINT64_C(1099511628211);
  hash = (hash ^ ts_node_is_missing(node)) * UINT64_C(1099511628211);
  uint32_t count = ts_node_child_count(node);
  hash = (hash ^ count) * UINT64_C(1099511628211);
  for (uint32_t i = 0; i < count; i++) hash = digest_node(ts_node_child(node, i), hash);
  return hash;
}
uint64_t lab_tree_digest(const TSTree *tree) { return digest_node(ts_tree_root_node(tree), UINT64_C(14695981039346656037)); }
