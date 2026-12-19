//Advanced settings, only for the pros XD

//DEBUG: when true, replaces the normal protocol output with a fixed 8-value comma-separated
//print of fingerPos[0..7] (flexion thumb/index/middle/ring/pinky, then splay thumb/index/middle).
//Plotter-friendly: fixed column count, no protocol text, no button letters. Set back to false
//for normal operation - never run this true at the same time as expecting SteamVR/the driver to work.
#define DEBUG_PLOT_FINGERPOS false

//DEBUG: when true, prints the pin-27-selected target finger's sin/cos/flexion min/max/current
//instead of the normal protocol output. Mutually exclusive with DEBUG_PLOT_FINGERPOS and normal operation.
#define DEBUG_PRINT_TARGET false

#define LOOP_TIME 1 //How much time between data sends (ms), set to 0 for a good time :)
#define SENSOR_CORE 0 //core for the sensor task (core 1 tested under BLE: no noise benefit)
#define SENSOR_PERIOD_MS 4
#define SUPPLY_REFERENCE_READS 4        //reference reads averaged per scan (its own noise would leak into every channel)
#define SUPPLY_REFERENCE_SETTLE_US 200  //extra settle for the reference: 10k/10k divider into the 10nF SIG cap ~ 50us per tau
#define SUPPLY_REFERENCE_SETTLE_SCANS 250 //~1 s at 250 scans/s: how slowly the "normal" level follows (ignores dips) //dual core: the sensor task scans once every this many ms (fixed rate; ZStats shows scan time)
#define CALIBRATION_LOOPS 3000//How many loops should be calibrated. Set to -1 to always be calibrated.

//Encoding
#define ENCODING ENCODE_ALPHA

#define NUM_FINGERS 5

//Bluetooth advaned settings
#define BT_ECHO false//Should the bluetooth data be echoed over serial for debugging

//ESP32 Specific Settings
#define ESP32_DUAL_CORE true //Should inputs be handled on a separate core for communication for more accurate rotation counting

//Finger indeces (not used for legacy)
#define PINKY_IND 4
#define RING_IND 3
#define MIDDLE_IND 2
#define INDEX_IND 1
#define THUMB_IND 0

//Automatically set ANALOG_MAX depending on the microcontroller
#if defined(__AVR__)
#define ANALOG_MAX 1023
#elif defined(ESP32)
#define ANALOG_MAX 4095 
#endif


#define MULTIPLEXER_DELAY   30 //dropped from 150 - the slow per-finger sample rate was causing the sin/cos unwrap math to miss fast rotation, and INTERFILTER_ALL filtering should cover most of the noise benefit independently of this delay.


//ANALOG_MAX OVERRIDE:
//#define ANALOG_MAX 4095 //uncomment and set as needed

#ifndef ANALOG_MAX
#error "This board doesn't have an auto ANALOG_MAX assignment, please set it manually by uncommenting the line below ANALOG_MAX OVERRIDE in AdvancedConfig.h"
#endif

//Filtering and clamping analog inputs
#define CLAMP_ANALOG_MAP true //clamp the mapped analog values from 0 to ANALOG_MAX

// Enable and set min and max to match your sensor's expected raw value range
// This discards any spurious values outside of the useful range
#define CLAMP_SENSORS false  //clamp the raw sensor values
#define CLAMP_MIN 0  //the minimum value from the flexion sensors
#define CLAMP_MAX ANALOG_MAX  //the maximum value from the flexion sensors

// You must install RunningMedian library to use this feature
// https://www.arduino.cc/reference/en/libraries/runningmedian/
#define ENABLE_MEDIAN_FILTER true //use the median of the previous values, helps reduce noise
#define MEDIAN_SAMPLES 20

//intermediate filtering. Options are INTERFILTER_NONE, INTERFILTER_LIMITS (filter is only used for limit calib), INTERFILTER_ALL (filter all the way)
#define INTERFILTER_MODE INTERFILTER_ALL
#define INTERFILTER_SAMPLES 5 //was 10: a 10-loop median spans too much rotation on fast fists and scrambles the angle (GloveSim)

//ESP dual core hardware check
#if defined(ESP32) && ESP32_DUAL_CORE
  #define ESP32_DUAL_CORE_SET true
#endif
