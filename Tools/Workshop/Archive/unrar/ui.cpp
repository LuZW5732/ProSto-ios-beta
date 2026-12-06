#include "rar.hpp"

namespace ps_unrar {

#include "uicommon.cpp"

#ifdef SILENT
#include "uisilent.cpp"
#else




#include "uiconsole.cpp"

#endif

} // namespace ps_unrar
