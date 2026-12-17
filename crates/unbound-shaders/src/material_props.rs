//! Owned material properties and globally interned shader property names shared by
//! ShaderLab material resolution (`materials`) and the runtime render protocol.
use std::sync::{
    OnceLock, RwLock,
    atomic::{AtomicPtr, AtomicUsize, Ordering},
};

/// A globally interned, `Copy` string identifier (`u32`) for render-stream property names, shader
/// keywords, pass tags, and compute identifiers.
///
/// Resolving back to `&'static str` via [`PropName::as_str`] is lock-free and allocation-free.
/// Equality and hashing operate directly on the compact `u32` ID.
#[derive(Clone, Copy, Default, PartialEq, Eq, Hash, PartialOrd, Ord)]
pub struct PropName(u32);

impl PropName {
    /// The empty string `""`, always assigned ID `0`.
    pub const EMPTY: PropName = PropName(0);

    /// Interns `s`, returning its process-wide stable [`PropName`].
    pub fn intern(s: &str) -> PropName {
        if s.is_empty() {
            return PropName::EMPTY;
        }
        prop_interner::intern(s)
    }

    /// Returns the existing [`PropName`] for `s` without inserting it.
    pub fn try_get(s: &str) -> Option<PropName> {
        if s.is_empty() {
            return Some(PropName::EMPTY);
        }
        prop_interner::try_get(s)
    }

    /// Returns the raw numeric identifier.
    #[inline]
    pub const fn id(self) -> u32 {
        self.0
    }

    /// Returns the underlying string slice without locking or allocating.
    #[inline]
    pub fn as_str(self) -> &'static str {
        if self.0 == 0 {
            return "";
        }
        prop_interner::resolve(self.0)
    }
}

impl std::ops::Deref for PropName {
    type Target = str;

    #[inline]
    fn deref(&self) -> &str {
        self.as_str()
    }
}

impl AsRef<str> for PropName {
    #[inline]
    fn as_ref(&self) -> &str {
        self.as_str()
    }
}

impl std::fmt::Display for PropName {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(self.as_str())
    }
}

impl std::fmt::Debug for PropName {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        std::fmt::Debug::fmt(self.as_str(), f)
    }
}

impl From<&str> for PropName {
    #[inline]
    fn from(s: &str) -> Self {
        PropName::intern(s)
    }
}

impl From<String> for PropName {
    #[inline]
    fn from(s: String) -> Self {
        PropName::intern(&s)
    }
}

impl From<&String> for PropName {
    #[inline]
    fn from(s: &String) -> Self {
        PropName::intern(s.as_str())
    }
}

impl PartialEq<str> for PropName {
    #[inline]
    fn eq(&self, other: &str) -> bool {
        self.as_str() == other
    }
}

impl PartialEq<&str> for PropName {
    #[inline]
    fn eq(&self, other: &&str) -> bool {
        self.as_str() == *other
    }
}

impl PartialEq<String> for PropName {
    #[inline]
    fn eq(&self, other: &String) -> bool {
        self.as_str() == other.as_str()
    }
}

impl PartialEq<PropName> for &str {
    #[inline]
    fn eq(&self, other: &PropName) -> bool {
        *self == other.as_str()
    }
}

impl PartialEq<PropName> for String {
    #[inline]
    fn eq(&self, other: &PropName) -> bool {
        self.as_str() == other.as_str()
    }
}

mod prop_interner {
    use super::*;

    const PAGE_SHIFT: u32 = 10;
    const PAGE_SIZE: usize = 1 << PAGE_SHIFT;
    const PAGE_MASK: usize = PAGE_SIZE - 1;
    const MAX_PAGES: usize = 4096;

    struct Slot {
        ptr: AtomicPtr<u8>,
        len: AtomicUsize,
    }

    static PAGES: [AtomicPtr<[Slot; PAGE_SIZE]>; MAX_PAGES] =
        [const { AtomicPtr::new(std::ptr::null_mut()) }; MAX_PAGES];

    struct State {
        map: rustc_hash::FxHashMap<&'static str, PropName>,
        next_id: u32,
    }

    fn state() -> &'static RwLock<State> {
        static STATE: OnceLock<RwLock<State>> = OnceLock::new();
        STATE.get_or_init(|| {
            RwLock::new(State {
                map: rustc_hash::FxHashMap::default(),
                next_id: 1,
            })
        })
    }

    pub(super) fn try_get(s: &str) -> Option<PropName> {
        let guard = state().read().unwrap_or_else(|e| e.into_inner());
        guard.map.get(s).copied()
    }

    pub(super) fn intern(s: &str) -> PropName {
        let lock = state();
        {
            let guard = lock.read().unwrap_or_else(|e| e.into_inner());
            if let Some(&id) = guard.map.get(s) {
                return id;
            }
        }
        let mut guard = lock.write().unwrap_or_else(|e| e.into_inner());
        if let Some(&id) = guard.map.get(s) {
            return id;
        }
        let id = guard.next_id;
        let page_idx = (id >> PAGE_SHIFT) as usize;
        let slot_idx = (id as usize) & PAGE_MASK;
        assert!(
            page_idx < MAX_PAGES,
            "PropName interner capacity exceeded ({id} unique names)"
        );
        let mut page_ptr = PAGES[page_idx].load(Ordering::Relaxed);
        if page_ptr.is_null() {
            let boxed: Box<[Slot; PAGE_SIZE]> = Box::new(std::array::from_fn(|_| Slot {
                ptr: AtomicPtr::new(std::ptr::null_mut()),
                len: AtomicUsize::new(0),
            }));
            page_ptr = Box::into_raw(boxed);
            PAGES[page_idx].store(page_ptr, Ordering::Release);
        }
        let leaked: &'static str = Box::leak(s.to_owned().into_boxed_str());
        let slot = unsafe { &(*page_ptr)[slot_idx] };
        slot.len.store(leaked.len(), Ordering::Relaxed);
        slot.ptr
            .store(leaked.as_ptr() as *mut u8, Ordering::Release);
        let prop = PropName(id);
        guard.next_id = id + 1;
        guard.map.insert(leaked, prop);
        prop
    }

    #[inline]
    pub(super) fn resolve(id: u32) -> &'static str {
        let page_idx = (id >> PAGE_SHIFT) as usize;
        let slot_idx = (id as usize) & PAGE_MASK;
        let page_ptr = PAGES[page_idx].load(Ordering::Acquire);
        debug_assert!(!page_ptr.is_null());
        let slot = unsafe { &(*page_ptr)[slot_idx] };
        let ptr = slot.ptr.load(Ordering::Acquire);
        let len = slot.len.load(Ordering::Relaxed);
        unsafe { std::str::from_utf8_unchecked(std::slice::from_raw_parts(ptr, len)) }
    }
}

#[derive(Debug, Clone, PartialEq)]
pub enum PropertyValue {
    Float(f32),
    Vector([f32; 4]),
    Texture {
        handle: u64,
        st: [f32; 4],
    },
    Int(i32),
    Matrix([f32; 16]),
    /// A graphics or compute buffer's handle.
    Buffer(u64),
    /// An array uniform: elements of `components` floats each (4 vectors, 16 matrices); 0:
    /// consecutive values copied from the uniform's offset (ComputeShader.SetFloats). The
    /// data is shared: the draws of one instanced call reference one array (render
    /// protocol 12).
    Array {
        components: u32,
        data: std::sync::Arc<[f32]>,
    },
    /// A texture mip level bound for random writes (a compute kernel's RW texture).
    Image {
        handle: u64,
        mip: i32,
    },
}

/// Positions of properties by interned [`PropName`]. A clone starts empty; an index that no
/// longer fits the properties (they changed after it was built) is not trusted.
///
/// A Unity material stores floats, ints, colors/vectors, textures, buffers, matrices and arrays
/// in separate sheets, so a serialized material whose shader changed can carry entries of
/// different kinds under the same name (for example a stale color `_Color` alongside a texture
/// `_Color`). `has_duplicates` is `false` for the common case so kind-aware lookups stay O(1)
/// with no extra allocations, and only scans past the first entry when duplicate names exist.
#[derive(Default)]
pub struct PropertyIndex(OnceLock<(usize, bool, rustc_hash::FxHashMap<PropName, u32>)>);

impl Clone for PropertyIndex {
    fn clone(&self) -> Self {
        Self::default()
    }
}

impl std::fmt::Debug for PropertyIndex {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str("PropertyIndex")
    }
}

impl PropertyIndex {
    #[inline]
    fn get_or_build(
        &self,
        properties: &[(PropName, PropertyValue)],
    ) -> &(usize, bool, rustc_hash::FxHashMap<PropName, u32>) {
        self.0.get_or_init(|| {
            let mut map = rustc_hash::FxHashMap::default();
            let mut has_duplicates = false;
            for (i, &(n, _)) in properties.iter().enumerate() {
                if map.contains_key(&n) {
                    has_duplicates = true;
                } else {
                    map.insert(n, i as u32);
                }
            }
            (properties.len(), has_duplicates, map)
        })
    }

    /// The value of `name` in `properties` (the first one of that name).
    pub fn find_prop<'p>(
        &self,
        properties: &'p [(PropName, PropertyValue)],
        name: PropName,
    ) -> Option<&'p PropertyValue> {
        let (len, _, map) = self.get_or_build(properties);
        if *len == properties.len() {
            return match map.get(&name) {
                Some(&i) => match properties.get(i as usize) {
                    Some((n, v)) if *n == name => Some(v),
                    _ => properties.iter().find(|(n, _)| *n == name).map(|(_, v)| v),
                },
                None => None,
            };
        }
        properties.iter().find(|(n, _)| *n == name).map(|(_, v)| v)
    }

    /// The first value of `name` in `properties` matching `pred`.
    #[inline]
    pub fn find_prop_matching<'p>(
        &self,
        properties: &'p [(PropName, PropertyValue)],
        name: PropName,
        pred: impl Fn(&PropertyValue) -> bool,
    ) -> Option<&'p PropertyValue> {
        let (len, has_duplicates, map) = self.get_or_build(properties);
        if *len == properties.len() {
            let &i = map.get(&name)?;
            let idx = i as usize;
            if let Some((n, v)) = properties.get(idx)
                && *n == name
            {
                if pred(v) {
                    return Some(v);
                }
                if !*has_duplicates {
                    return None;
                }
                return properties[idx + 1..]
                    .iter()
                    .find(|(n, v)| *n == name && pred(v))
                    .map(|(_, v)| v);
            }
        }
        properties
            .iter()
            .find(|(n, v)| *n == name && pred(v))
            .map(|(_, v)| v)
    }

    /// The value of `name` in `properties` (the first one of that name).
    pub fn find<'p>(
        &self,
        properties: &'p [(PropName, PropertyValue)],
        name: &str,
    ) -> Option<&'p PropertyValue> {
        let prop = PropName::try_get(name)?;
        self.find_prop(properties, prop)
    }
}

#[derive(Debug, Clone, Default)]
pub struct Material {
    pub shader: String,
    pub render_queue: i32,
    pub keywords: Vec<String>,
    pub properties: Vec<(PropName, PropertyValue)>,
    /// Where each property is, built on the first lookup (renderers look properties up per
    /// uniform per draw).
    pub index: PropertyIndex,
}

impl Material {
    pub fn get(&self, name: &str) -> Option<&PropertyValue> {
        self.index.find(&self.properties, name)
    }

    pub fn get_prop(&self, name: PropName) -> Option<&PropertyValue> {
        self.index.find_prop(&self.properties, name)
    }

    /// Texture property of `name`, ignoring non-texture properties that share the name.
    pub fn get_texture(&self, name: &str) -> Option<&PropertyValue> {
        let prop = PropName::try_get(name)?;
        self.get_texture_prop(prop)
    }

    /// Texture property of `name`, ignoring non-texture properties that share the name.
    #[inline]
    pub fn get_texture_prop(&self, name: PropName) -> Option<&PropertyValue> {
        self.index.find_prop_matching(&self.properties, name, |v| {
            matches!(v, PropertyValue::Texture { .. })
        })
    }

    /// Buffer property of `name`, ignoring non-buffer properties that share the name.
    #[inline]
    pub fn get_buffer_prop(&self, name: PropName) -> Option<&PropertyValue> {
        self.index.find_prop_matching(&self.properties, name, |v| {
            matches!(v, PropertyValue::Buffer(_))
        })
    }

    /// Array property of `name`, ignoring non-array properties that share the name.
    #[inline]
    pub fn get_array_prop(&self, name: PropName) -> Option<&PropertyValue> {
        self.index.find_prop_matching(&self.properties, name, |v| {
            matches!(v, PropertyValue::Array { .. })
        })
    }

    /// Uniform value property (`Float`, `Int`, `Vector`, `Matrix`, `Array`) of `name`, ignoring
    /// texture, buffer and image properties that share the name.
    pub fn get_value(&self, name: &str) -> Option<&PropertyValue> {
        let prop = PropName::try_get(name)?;
        self.get_value_prop(prop)
    }

    /// Uniform value property (`Float`, `Int`, `Vector`, `Matrix`, `Array`) of `name`, ignoring
    /// texture, buffer and image properties that share the name.
    #[inline]
    pub fn get_value_prop(&self, name: PropName) -> Option<&PropertyValue> {
        self.index.find_prop_matching(&self.properties, name, |v| {
            matches!(
                v,
                PropertyValue::Float(_)
                    | PropertyValue::Int(_)
                    | PropertyValue::Vector(_)
                    | PropertyValue::Matrix(_)
                    | PropertyValue::Array { .. }
            )
        })
    }
}
