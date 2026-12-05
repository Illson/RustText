// Laboratory ABI only. Nucleo upstream remains MPL-2.0; see NativeSources.json.
use nucleo_matcher::{pattern::{AtomKind, CaseMatching, Normalization, Pattern}, Config, Matcher, Utf32String};
use std::{alloc::{GlobalAlloc, Layout, System}, cmp::Reverse, collections::BinaryHeap, slice, str,
    sync::atomic::{AtomicU32, AtomicU64, Ordering}};

struct Tracking;
static LIVE: AtomicU64 = AtomicU64::new(0);
static PEAK: AtomicU64 = AtomicU64::new(0);
static ALLOCS: AtomicU64 = AtomicU64::new(0);
fn added(size: usize) {
    let live = LIVE.fetch_add(size as u64, Ordering::Relaxed) + size as u64;
    PEAK.fetch_max(live, Ordering::Relaxed);
    ALLOCS.fetch_add(1, Ordering::Relaxed);
}
unsafe impl GlobalAlloc for Tracking {
    unsafe fn alloc(&self, layout: Layout) -> *mut u8 {
        let p = System.alloc(layout); if !p.is_null() { added(layout.size()); } p
    }
    unsafe fn alloc_zeroed(&self, layout: Layout) -> *mut u8 {
        let p = System.alloc_zeroed(layout); if !p.is_null() { added(layout.size()); } p
    }
    unsafe fn dealloc(&self, p: *mut u8, layout: Layout) {
        LIVE.fetch_sub(layout.size() as u64, Ordering::Relaxed); System.dealloc(p, layout);
    }
    unsafe fn realloc(&self, p: *mut u8, layout: Layout, size: usize) -> *mut u8 {
        let next = System.realloc(p, layout, size);
        if !next.is_null() { LIVE.fetch_sub(layout.size() as u64, Ordering::Relaxed); added(size); } next
    }
}
#[global_allocator] static ALLOCATOR: Tracking = Tracking;

pub struct Index {
    names: Vec<Utf32String>, matcher: Matcher, results: Vec<(u32, usize)>,
    heap: BinaryHeap<Reverse<(u32, Reverse<usize>)>>, indices: Vec<u32>,
}
#[repr(C)] #[derive(Clone, Copy)] pub struct ResultRow { index: u32, score: u32 }
#[no_mangle] pub extern "C" fn nm_live() -> u64 { LIVE.load(Ordering::Relaxed) }
#[no_mangle] pub extern "C" fn nm_peak() -> u64 { PEAK.load(Ordering::Relaxed) }
#[no_mangle] pub extern "C" fn nm_allocs() -> u64 { ALLOCS.load(Ordering::Relaxed) }
#[no_mangle] pub extern "C" fn nm_reset() { PEAK.store(LIVE.load(Ordering::Relaxed), Ordering::Relaxed); ALLOCS.store(0, Ordering::Relaxed); }
#[no_mangle] pub extern "C" fn nm_create(capacity: u32) -> *mut Index {
    Box::into_raw(Box::new(Index { names: Vec::with_capacity(capacity as usize), matcher: Matcher::new(Config::DEFAULT.match_paths()),
        results: Vec::new(), heap: BinaryHeap::with_capacity(20), indices: Vec::with_capacity(256) }))
}
#[no_mangle] pub unsafe extern "C" fn nm_destroy(index: *mut Index) { if !index.is_null() { drop(Box::from_raw(index)); } }
#[no_mangle] pub unsafe extern "C" fn nm_add(index: *mut Index, bytes: *const u8, length: u32) -> i32 {
    if index.is_null() || bytes.is_null() { return -1; }
    let Ok(text) = str::from_utf8(slice::from_raw_parts(bytes, length as usize)) else { return -1; };
    (*index).names.push(Utf32String::from(text)); 0
}
#[no_mangle] pub unsafe extern "C" fn nm_query(index: *mut Index, bytes: *const u8, length: u32, heap: u32,
    output: *mut ResultRow, capacity: u32, cancel: *const AtomicU32) -> i32 {
    if index.is_null() || bytes.is_null() || output.is_null() || capacity == 0 { return -2; }
    let index = &mut *index;
    let Ok(needle) = str::from_utf8(slice::from_raw_parts(bytes, length as usize)) else { return -2; };
    let pattern = Pattern::new(needle, CaseMatching::Smart, Normalization::Smart, AtomKind::Fuzzy);
    index.results.clear(); index.heap.clear();
    for (i, name) in index.names.iter().enumerate() {
        if i % 256 == 0 && !cancel.is_null() && (*cancel).load(Ordering::Acquire) != 0 { return -1; }
        if let Some(score) = pattern.score(name.slice(..), &mut index.matcher) {
            if heap == 0 { index.results.push((score, i)); }
            else {
                let key = (score, Reverse(i));
                if index.heap.len() < capacity as usize { index.heap.push(Reverse(key)); }
                else if key > index.heap.peek().unwrap().0 { index.heap.pop(); index.heap.push(Reverse(key)); }
            }
        }
    }
    if heap != 0 { index.results.extend(index.heap.drain().map(|Reverse((score, Reverse(i)))| (score, i))); }
    index.results.sort_unstable_by(|a, b| b.0.cmp(&a.0).then(a.1.cmp(&b.1)));
    let count = index.results.len().min(capacity as usize);
    for (slot, (score, i)) in slice::from_raw_parts_mut(output, count).iter_mut().zip(&index.results) {
        *slot = ResultRow { index: *i as u32, score: *score };
    }
    count as i32
}
#[no_mangle] pub unsafe extern "C" fn nm_indices(index: *mut Index, item: u32, bytes: *const u8, length: u32,
    output: *mut u32, capacity: u32) -> i32 {
    if index.is_null() || bytes.is_null() || output.is_null() { return -2; }
    let index = &mut *index;
    let Some(name) = index.names.get(item as usize) else { return -2; };
    let Ok(needle) = str::from_utf8(slice::from_raw_parts(bytes, length as usize)) else { return -2; };
    let pattern = Pattern::new(needle, CaseMatching::Smart, Normalization::Smart, AtomKind::Fuzzy);
    index.indices.clear();
    if pattern.indices(name.slice(..), &mut index.matcher, &mut index.indices).is_none() { return -1; }
    index.indices.sort_unstable(); index.indices.dedup();
    if index.indices.len() > capacity as usize { return -2; }
    slice::from_raw_parts_mut(output, index.indices.len()).copy_from_slice(&index.indices);
    index.indices.len() as i32
}
