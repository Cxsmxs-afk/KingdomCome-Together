.PHONY: check
check:
	@set -eu; exe=$$(mktemp); trap 'rm -f "$$exe"' EXIT; \
	$(CXX) -std=c++17 -O2 -ffunction-sections -fdata-sections -Wl,--gc-sections \
	    -I../m01/platform -I../ff-platform pair.cpp -o "$$exe"; "$$exe"
