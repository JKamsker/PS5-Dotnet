include $(PS5_PAYLOAD_SDK)/toolchain/prospero.mk
all: capprobe.elf ctxprobe.elf memprobe.elf flexprobe.elf ctxprobe2.elf stackprobe.elf sysprobe.elf ipcprobe.elf execprobe.elf
%.elf: %.cpp
	$(CXX) -std=c++17 -O1 -g -Wall -pthread -o $@ $< -lSceRandom -ldl
