//! InkSense native engine. Protocol and pen processing are platform independent.
pub mod pen;
pub mod protocol;
#[cfg(windows)]
mod video;
