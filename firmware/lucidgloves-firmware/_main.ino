#include <mutex>
#define ALWAYS_CALIBRATING CALIBRATION_LOOPS == -1

#define CALIB_OVERRIDE false
#if USING_CALIB_PIN && COMMUNICATION == COMM_SERIAL && PIN_CALIB == 0 && !CALIB_OVERRIDE
  #error "You can't set your calibration pin to 0 over usb. You can calibrate with the BOOT button when using bluetooth only. Set CalibOverride to true to override this."
#endif

bool calibrate = false;
bool calibButton = false;
bool lastCalibButtonState = false;
unsigned long calibButtonPressStartMillis = 0;
const unsigned long REST_POSE_TAP_MAX_MS = 500; //press shorter than this = tap = re-zero (hand open)
//Holding the button used to wipe the limits and turn counters every loop and restart the onboard sweep;
//calibration lives in the helper now, so a hold does nothing here (the helper sees the button as "O").
int* fingerPos = (int[]){0,0,0,0,0,0,0,0,0,0};

ICommunication* comm;

#if ESP32_DUAL_CORE_SET
//std::mutex fingerPosMutex;
ordered_lock* fingerPosLock = new ordered_lock();
TaskHandle_t Task1;
int threadLoops = 1;
int totalLocks = 0;
int lastMicros = 0;
int fullLoopTime = 0;
int fullLoopTotal = 0;
//Scans at a fixed rate (SENSOR_PERIOD_MS). This used to run flat out and sleep 1 ms every 100 scans to feed the
//watchdog; that pause shifted when the send loop transmitted, and the transmit landed mid-scan as a periodic
//~3 Hz spike on a few channels. Now: sleep after every scan (evenly spaced samples, the idle task always runs),
//and only hold the lock while publishing the finished scan.
void getInputs(void* parameter){
    TickType_t lastWake = xTaskGetTickCount();
    for(;;){
      unsigned long scanStart = micros();
      bool resetLimits = commandReset; //only on an explicit ZResetCalibration
      commandReset = false;
      getFingerPositions(calibrate, resetLimits); //only this task writes the working values

      fingerPosLock->lock();
      totalLocks++;
      publishSnapshot();
      fingerPosLock->unlock();

      recordScanTime(micros() - scanStart);
      recordNoise();
      threadLoops++;
      //a scan that overran its slot still sleeps one tick, so core 0's idle task (watchdog) always gets to run
      if (xTaskDelayUntil(&lastWake, pdMS_TO_TICKS(SENSOR_PERIOD_MS)) == pdFALSE){
        vTaskDelay(1);
        lastWake = xTaskGetTickCount();
      }
    }
}
#endif

//raw mode sends the median-filtered readings: radio activity (BLE/BT) puts single-scan spikes on every channel,
//and a 5-scan median (~20 ms) removes them. ZNoise still reports the unfiltered readings.
void publishSnapshot(){
  for (int i = 0; i < 10; i++) publishedSnapshot.fingerPos[i] = fingerPos[i];
  for (int i = 0; i < NUM_FINGERS; i++){
    #if INTERFILTER_MODE != INTERFILTER_NONE && FLEXION_MIXING == MIXING_SINCOS
    publishedSnapshot.sinRaw[i] = lastSinFiltered[i];
    publishedSnapshot.cosRaw[i] = lastCosFiltered[i];
    #else
    publishedSnapshot.sinRaw[i] = lastSinRaw[i];
    publishedSnapshot.cosRaw[i] = lastCosRaw[i];
    #endif
    publishedSnapshot.splayRaw[i] = lastSplayFiltered[i];
    publishedSnapshot.centiTurns[i] = lastTotalCentiTurns[i];
  }
}

//called after every scan by whichever loop does the scanning
void recordNoise(){
  if (noiseResetRequested){
    for (int i = 0; i < 15; i++){ noiseSum[i] = 0; noiseSumSquares[i] = 0; }
    for (int k = 0; k < 2; k++) for (int i = 0; i < 10; i++){ filteredSum[k][i] = 0; filteredSumSquares[k][i] = 0; }
    noiseSampleCount = 0;
    noiseResetRequested = false;
  }
  historyIndex = (historyIndex + 1) % 5;
  for (int finger = 0; finger < NUM_FINGERS; finger++){
    sinHistory[finger][historyIndex] = lastSinRaw[finger];
    cosHistory[finger][historyIndex] = lastCosRaw[finger];
    double sinAverage = 0, cosAverage = 0;
    for (int k = 0; k < 5; k++){ sinAverage += sinHistory[finger][k]; cosAverage += cosHistory[finger][k]; }
    double values[2][2] = {{(double)lastSinFiltered[finger], (double)lastCosFiltered[finger]}, {sinAverage / 5, cosAverage / 5}};
    for (int kind = 0; kind < 2; kind++) for (int axis = 0; axis < 2; axis++){
      filteredSum[kind][finger * 2 + axis] += values[kind][axis];
      filteredSumSquares[kind][finger * 2 + axis] += values[kind][axis] * values[kind][axis];
    }
  }
  for (int finger = 0; finger < NUM_FINGERS; finger++){
    int values[3] = {lastSinRaw[finger], lastCosRaw[finger], lastSplayRaw[finger]};
    for (int k = 0; k < 3; k++){
      noiseSum[finger * 3 + k] += values[k];
      noiseSumSquares[finger * 3 + k] += (double)values[k] * values[k];
    }
  }
  noiseSampleCount++;
}

void recordScanTime(unsigned long duration){
  scanCount++;
  scanMicrosTotal += duration;
  if (duration > scanMicrosMax) scanMicrosMax = duration;
}

int loops = 0;
void setup() {
  
  Serial.begin(115200);
  #ifndef ESP32S3
  pinMode(32, INPUT); //no pull-up: 32 is often a finger sensor, and it would pull the reading up
  #endif
  pinMode(DEBUG_LED, OUTPUT);
  #ifdef NEOPIXEL 
  neopixelWrite(DEBUG_LED,RGB_BRIGHTNESS,0,0); // Red 
  #else   
  digitalWrite(DEBUG_LED, HIGH); 
  #endif 
  #if COMMUNICATION == COMM_SERIAL
    comm = new SerialCommunication();
  #elif COMMUNICATION == COMM_BTSERIAL
    comm = new BTSerialCommunication();
  #elif COMMUNICATION == COMM_BLESERIAL
    comm = new BLESerialCommunication();
  #endif  
  comm->start();
  #if COMMUNICATION == COMM_BLESERIAL || COMMUNICATION == COMM_BTSERIAL
  packetIntervalMs = RADIO_PACKET_INTERVAL_MS; //radio links: fewer packets = fewer spikes on the sensor readings
  #endif
  setupInputs();

  #if USING_FORCE_FEEDBACK
    setupServoHaptics();  
  #endif

  #if USING_HAPTIC_MOTOR
    pinMode(PIN_HAPTIC_MOTOR, OUTPUT);
  #endif

  buildInfoReply(); //announce the firmware (sent on the first loop)
  
  #if ESP32_DUAL_CORE_SET
    xTaskCreatePinnedToCore(
      getInputs, /* Function to implement the task */
      "Get_Inputs", /* Name of the task */
      10000,  /* Stack size in words */
      NULL,  /* Task input parameter */
      1,  /* Priority: above idle, so background work on core 0 can't interrupt a scan mid-read */
      &Task1,  /* Task handle. */
      SENSOR_CORE); /* Core where the task should run */
  #endif
}


int lastMainMicros = micros();
int mainMicros = 0;
int mainMicrosTotal = 0;
int mainloops = 1;

int target = 1; //which finger DEBUG_PRINT_TARGET watches: 0=thumb, 1=index, 2=middle, 3=ring, 4=pinky

void loop() {
  mainloops++;
  mainMicros = micros() - lastMainMicros;
  mainMicrosTotal += mainMicros;
  lastMainMicros = micros();

  //GPIO27 is also the mux's S0 select line (driven as an output, toggling constantly during
  //scans), so reading it back here never reflected a real button - this never worked once the
  //mux was connected. To pick which finger DEBUG_PRINT_TARGET watches, just edit `target` above
  //(0=thumb, 1=index, 2=middle, 3=ring, 4=pinky) and reflash.

  if (comm->isOpen()){
    #if USING_CALIB_PIN
    calibButton = !(experimentFlags & 2) && getButton(PIN_CALIB) != INVERT_CALIB;
    //Serial.println(getButton(PIN_CALIB));
    if (calibButton && !lastCalibButtonState){
      calibButtonPressStartMillis = millis();
    }
    if (!calibButton && lastCalibButtonState){
      if (millis() - calibButtonPressStartMillis < REST_POSE_TAP_MAX_MS){
        requestRestPoseCapture();
      }
    }
    lastCalibButtonState = calibButton;
    #else
    calibButton = false;
    #endif


    //onboard calibration sweep: runs at boot and on ZCalibrate. Only matters for fingers without app
    //calibration (those use the helper's values via hostCurlPosition).
    if (commandCalibrate){ //host asked for a calibration sweep
      loops = 0;
      commandCalibrate = false;
    }

    //bool calibrate = false;
    if (loops < CALIBRATION_LOOPS || ALWAYS_CALIBRATING){
      calibrate = true;
      loops++;
    }
    else{
      calibrate = false;
    }

    //the LED used to blink during the onboard calibration sweep; calibration lives in the helper now,
    //so it just stays on (set once in setup)

    #if !ESP32_DUAL_CORE_SET
      unsigned long scanStart = micros();
      bool resetLimits = commandReset; //only on an explicit ZResetCalibration
      commandReset = false;
      getFingerPositions(calibrate, resetLimits);
      publishSnapshot();
      recordScanTime(micros() - scanStart);
      recordNoise();
    #endif

    //latest finished scan (brief lock: the sensor task only holds it while publishing)
    SensorSnapshot snapshot;
    {
      #if ESP32_DUAL_CORE_SET
      fingerPosLock->lock();
      #endif
      snapshot = publishedSnapshot;
      #if ESP32_DUAL_CORE_SET
      fingerPosLock->unlock();
      #endif
    }
    int* fingerPosCopy = snapshot.fingerPos;

    bool readButtons = !(experimentFlags & 2);
    bool joyButton = readButtons && getButton(PIN_JOY_BTN) != INVERT_JOY;

    #if TRIGGER_GESTURE
    bool triggerButton = triggerGesture(fingerPosCopy);
    #else
    bool triggerButton = readButtons && getButton(PIN_TRIG_BTN) != INVERT_TRIGGER;
    #endif

    bool aButton = readButtons && getButton(PIN_A_BTN) != INVERT_A;
    bool bButton = readButtons && getButton(PIN_B_BTN) != INVERT_B;

    #if GRAB_GESTURE
    bool grabButton = grabGesture(fingerPosCopy);
    #else
    bool grabButton = readButtons && getButton(PIN_GRAB_BTN) != INVERT_GRAB;
    #endif

    #if PINCH_GESTURE
    bool pinchButton = pinchGesture(fingerPosCopy);
    #else
    bool pinchButton = readButtons && getButton(PIN_PNCH_BTN) != INVERT_PINCH;
    #endif

    int* sinRawCopy = snapshot.sinRaw;
    int* cosRawCopy = snapshot.cosRaw;
    int* splayRawCopy = snapshot.splayRaw;
    int* turnsCopy = snapshot.centiTurns;
    bool menuButton = readButtons && menuPinIsFree() && getButton(PIN_MENU_BTN) != INVERT_MENU;

    #if DEBUG_PLOT_FINGERPOS
      for (int i = 0; i < 7; i++){
        Serial.print(fingerPosCopy[i]);
        Serial.print(",");
      }
      Serial.println(fingerPosCopy[7]);
    #elif DEBUG_PRINT_TARGET
      //print already happens inside getFingerPositions() - nothing to do here, just don't send the protocol
    #else
      static unsigned long lastPacketMillis = 0;
      bool packetDue = millis() - lastPacketMillis >= (unsigned long)packetIntervalMs;
      if (packetDue) lastPacketMillis = millis();
      if ((experimentFlags & 1) || !packetDue) {}
      else if (rawMode)
        comm->output(encodeRaw(sinRawCopy, cosRawCopy, splayRawCopy, turnsCopy, getJoyX(), getJoyY(), joyButton, triggerButton, aButton, bButton, grabButton, pinchButton, calibButton, menuButton));
      else
        comm->output(encode(fingerPosCopy, getJoyX(), getJoyY(), joyButton, triggerButton, aButton, bButton, grabButton, pinchButton, calibButton, menuButton));
    #endif

    if (commandReply[0] != 0){ //answer to a host command
      comm->output(commandReply);
      commandReply[0] = 0;
    }

    //host -> glove: commands, force feedback, haptics. Always read now (used to be force feedback builds only).
    char received[COMMAND_BUFFER_SIZE];
    if (comm->readData(received))
      handleIncoming(received);
    updateHaptics();

    delay((experimentFlags & 4) ? 20 : LOOP_TIME);
  }
}
